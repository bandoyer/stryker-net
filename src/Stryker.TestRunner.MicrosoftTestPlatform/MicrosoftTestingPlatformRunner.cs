using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions;
using Stryker.Abstractions.Exceptions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.Testing;
using Stryker.TestRunner.MicrosoftTestPlatform.Models;
using Stryker.TestRunner.Results;
using Stryker.TestRunner.Tests;
using static Stryker.Abstractions.Testing.ITestRunner;

namespace Stryker.TestRunner.MicrosoftTestPlatform;

/// <summary>
/// Individual test runner instance that handles test execution with mutation-specific
/// environment variables. Used by MicrosoftTestPlatformRunnerPool.
/// Maintains persistent test server connections per assembly to reduce process startup overhead.
/// Uses file-based mutant control to allow changing the active mutant without restarting processes.
/// </summary>
public class MicrosoftTestingPlatformRunner : IDisposable
{
    // One coverage file per test assembly. The injected MutantControl flushes coverage with an
    // unconditional overwrite on process exit, so with test hosts sharing a single file the last
    // flush to land replaces all the others: only one assembly's coverage survives, and which one
    // depends on server stop order and process shutdown timing. Giving every assembly's host its
    // own file and unioning them at read time makes coverage independent of both.
    internal readonly ConcurrentDictionary<string, string> _coverageFilePaths = new();
    internal readonly Dictionary<string, AssemblyTestServer> _assemblyServers = new();
    internal bool _disposed;
    internal bool _coverageMode;
    internal bool _perTestCoverageMode;

    private readonly int _id;
    private readonly Dictionary<string, List<TestNode>> _testsByAssembly;
    private readonly Dictionary<string, MtpTestDescription> _testDescriptions;
    private readonly TestSet _testSet;
    private readonly object _discoveryLock;
    private readonly ILogger _logger;
    private readonly string _mutantFilePath;
    private readonly string _runIdentity;
    private readonly string _coverageFilePathBase;
    private readonly IStrykerOptions? _options;
    private readonly object _serverLock = new();
    private readonly HashSet<string> _initializedPerTestFiles = new();
    private readonly HashSet<string> _reportedUnexpectedTests = new();
    private readonly Dictionary<string, int> _perTestEpochCounters = new();
    private readonly Dictionary<string, OncePerProcessCoverage> _oncePerProcessCoverage = new();
    private readonly ConcurrentDictionary<string, byte> _testsFailedDuringCoverage = new();
    private IReadOnlySet<string> _testsFailingWithoutMutation = new HashSet<string>();

    private TestCaseFilterExpression? _strykerSideFilter;

    private string RunnerId => $"MtpRunner-{_id}";

    /// <summary>
    /// Whether a test application applies <c>test-case-filter</c> itself through the MTP <c>--filter</c> option.
    /// Exposed for unit testing.
    /// </summary>
    internal Func<string, bool> SupportsNativeTestCaseFilter { get; init; } = DefaultTestServerConnectionFactory.SupportsTestCaseFilter;

    /// <summary>
    /// Creates the connections to the test hosts, or null for the default ones. Exposed for unit testing.
    /// </summary>
    internal ITestServerConnectionFactory? ConnectionFactory { get; init; }

    /// <summary>
    /// Path of the mutant-id control file this runner shares with its test hosts. Exposed for unit testing.
    /// </summary>
    internal string MutantFilePath => _mutantFilePath;

    /// <summary>
    /// The tests that ended in a failure while this runner captured coverage, when no mutation is active.
    /// </summary>
    internal IReadOnlyCollection<string> TestsFailedDuringCoverage => _testsFailedDuringCoverage.Keys.ToList();

    /// <summary>
    /// Records that a test failed while coverage was captured. Exposed for unit testing.
    /// </summary>
    internal void RecordTestFailedDuringCoverage(string testId) => _testsFailedDuringCoverage[testId] = 0;

    /// <summary>
    /// The mutants this runner saw covered only once per test host of <paramref name="assembly"/>,
    /// see <see cref="OncePerProcessCoverage"/>.
    /// </summary>
    internal IReadOnlyCollection<int> MutantsCoveredOncePerProcess(string assembly)
    {
        lock (_serverLock)
        {
            return _oncePerProcessCoverage.TryGetValue(assembly, out var coverage) ? coverage.Mutants.ToList() : [];
        }
    }

    /// <summary>
    /// Stops the given tests from killing mutants. They fail with no mutation active, so their failure says
    /// nothing about a mutant.
    /// </summary>
    internal void IgnoreFailuresOf(IReadOnlySet<string> tests) => _testsFailingWithoutMutation = tests;

    /// <summary>
    /// The tests whose failures this runner leaves out of a mutant's result. Exposed for unit testing.
    /// </summary>
    internal IReadOnlySet<string> TestsFailingWithoutMutation => _testsFailingWithoutMutation;

    /// <summary>
    /// What this runner knows about the coverage that depends on the state of a test host of <paramref name="assembly"/>.
    /// </summary>
    internal OncePerProcessCoverage OncePerProcessCoverageOf(string assembly)
    {
        lock (_serverLock)
        {
            if (!_oncePerProcessCoverage.TryGetValue(assembly, out var coverage))
            {
                _oncePerProcessCoverage[assembly] = coverage = new OncePerProcessCoverage();
            }

            return coverage;
        }
    }

    public MicrosoftTestingPlatformRunner(
        int id,
        Dictionary<string, List<TestNode>> testsByAssembly,
        Dictionary<string, MtpTestDescription> testDescriptions,
        TestSet testSet,
        object discoveryLock,
        ILogger logger,
        IStrykerOptions? options = null)
    {
        _id = id;
        _testsByAssembly = testsByAssembly;
        _testDescriptions = testDescriptions;
        _testSet = testSet;
        _discoveryLock = discoveryLock;
        _logger = logger;
        _options = options;

        // Create unique file paths for this runner to communicate with the test process.
        // The names embed the process id plus a per-instance nonce: coverage files are only deleted
        // once their path has been assigned, so a predictable name could let a run read a stale file
        // left behind by a crashed earlier run (same runner id, same assembly), and concurrent
        // Stryker processes could clobber each other's files. The nonce covers what the process id
        // alone does not (pid reuse, several runner instances with the same id in one process).
        // Shared by the mutant-id control file and all coverage files. Runner ids are pool-local,
        // so the control file also needs the full identity to prevent another runner's construction,
        // writes or disposal from changing this runner's active mutant.
        _runIdentity = $"{Environment.ProcessId}-{_id}-{Guid.NewGuid().ToString("N")[..8]}";
        _mutantFilePath = Path.Combine(Path.GetTempPath(), $"stryker-mutant-{_runIdentity}.txt");
        _coverageFilePathBase = Path.Combine(Path.GetTempPath(), $"stryker-coverage-{_runIdentity}");

        // Initialize with no active mutation
        WriteMutantIdToFile(-1);
    }

    public Task<bool> DiscoverTestsAsync(string assembly)
    {
        return DiscoverTestsInternalAsync(assembly);
    }

    public Task<ITestRunResult> InitialTestAsync(IProjectAndTests project)
    {
        var assemblies = project.GetTestAssemblies();
        return RunAllTestsAsync(assemblies, mutantId: -1, mutants: null, update: null);
    }

    public Task<ITestRunResult> TestMultipleMutantsAsync(
        IProjectAndTests project,
        ITimeoutValueCalculator? timeoutCalc,
        IReadOnlyList<IMutant> mutants,
        TestUpdateHandler? update)
    {
        var assemblies = project.GetTestAssemblies();

        // Determine which mutant to activate
        // When testing a single mutant, activate it; otherwise use -1 (no mutation)
        var mutantId = mutants.Count == 1 ? mutants[0].Id : -1;

        _logger.LogDebug("{RunnerId}: Testing mutant(s) [{Mutants}] with active mutation ID: {MutantId}",
            RunnerId, string.Join(",", mutants.Select(m => m.Id)), mutantId);

        return RunAllTestsAsync(assemblies, mutantId, mutants, update, timeoutCalc);
    }

    public async Task ResetServerAsync()
    {
        _logger.LogDebug("{RunnerId}: Resetting test servers to reload assemblies", RunnerId);

        lock (_serverLock)
        {
            foreach (var server in _assemblyServers.Values)
            {
                server.Dispose();
            }
            _assemblyServers.Clear();
        }

        _logger.LogDebug("{RunnerId}: Test servers reset complete", RunnerId);
        await Task.CompletedTask;
    }

    private void WriteMutantIdToFile(int mutantId)
    {
        try
        {
            // Publish the active mutant id as a fixed 4-byte int through a file-backed memory-mapped view.
            // The injected MutantControl maps the same file and reads the id on every IsActive call, so the
            // reused test host always sees the current mutant with no per-call file I/O. Both sides use
            // CreateFromFile with a null map name (file-backed maps work cross-platform, unlike named maps
            // which are Windows-only), and FileShare.ReadWrite lets the host keep the file mapped while we
            // update it between runs.
            using (var stream = new FileStream(_mutantFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
            using (var mmf = MemoryMappedFile.CreateFromFile(stream, null, sizeof(int), MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true))
            using (var accessor = mmf.CreateViewAccessor(0, sizeof(int), MemoryMappedFileAccess.Write))
            {
                accessor.Write(0, mutantId);
                accessor.Flush();
            }

            _logger.LogDebug("{RunnerId}: Wrote mutant ID {MutantId} to memory-mapped file {FilePath}",
                RunnerId, mutantId, _mutantFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to write mutant ID to memory-mapped file {FilePath}",
                RunnerId, _mutantFilePath);
        }
    }

    private Dictionary<string, string?> BuildEnvironmentVariables(string assembly)
    {
        var envVars = new Dictionary<string, string?>
        {
            ["STRYKER_MUTANT_FILE"] = _mutantFilePath
        };

        ExternalEnvironmentVariables.Add(envVars);

        // Add coverage filename when in coverage mode (MutantControl will combine with temp path).
        // Per-test (reused-process) capture uses its own assembly-scoped coverage/epoch file pair so
        // that other assembly servers kept warm on this runner don't race this one's flush.
        if (_perTestCoverageMode)
        {
            envVars["STRYKER_COVERAGE_FILE"] = Path.GetFileName(GetPerTestCoverageFilePath(assembly));
            envVars["STRYKER_COVERAGE_EPOCH_FILE"] = Path.GetFileName(GetPerTestEpochFilePath(assembly));
        }
        else if (_coverageMode)
        {
            envVars["STRYKER_COVERAGE_FILE"] = Path.GetFileName(GetCoverageFilePath(assembly));
        }

        return envVars;
    }

    /// <summary>
    /// Returns the coverage file path assigned to the given test assembly, assigning one on first
    /// use. The base embeds the process id, runner id and a per-instance nonce (files from other
    /// processes, runners and runner instances must not collide); the hash of the assembly path
    /// distinguishes assemblies in different directories that share a file name. The assembly name
    /// itself is only included, truncated, to keep the file recognizable when debugging.
    /// </summary>
    internal string GetCoverageFilePath(string assembly) =>
        _coverageFilePaths.GetOrAdd(assembly, static (path, basePath) =>
        {
            var name = new string(Path.GetFileNameWithoutExtension(path)
                .Select(c => char.IsLetterOrDigit(c) ? c : '-')
                .Take(32)
                .ToArray());
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..8];
            return $"{basePath}-{name}-{hash}.txt";
        }, _coverageFilePathBase);

    /// <summary>
    /// Enables or disables coverage capture mode. When enabled, the test process will track
    /// which mutations are covered and write the data to a file on process exit.
    /// </summary>
    public void SetCoverageMode(bool enabled)
    {
        lock (_serverLock)
        {
            if (_coverageMode == enabled)
            {
                // Already in the desired state; no action needed
                return;
            }

            _coverageMode = enabled;
            _logger.LogDebug("{RunnerId}: Coverage mode {Status}", RunnerId, enabled ? "enabled" : "disabled");

            // Reset servers to apply the new environment variables
            foreach (var server in _assemblyServers.Values)
            {
                server.Dispose();
            }
            _assemblyServers.Clear();
        }

        // Clean up any existing coverage files, even when enabling, to ensure we start fresh
        DeleteCoverageFiles();
    }

    /// <summary>
    /// Enables or disables per-test coverage capture mode ("perTest": tests run one at a time against a
    /// reused process, with coverage relayed after each test via <see cref="RunSingleTestForCoverageInReusedProcessAsync"/>).
    /// </summary>
    public void SetPerTestCoverageMode(bool enabled)
    {
        lock (_serverLock)
        {
            if (_perTestCoverageMode == enabled)
            {
                return;
            }

            _perTestCoverageMode = enabled;
            _logger.LogDebug("{RunnerId}: Per-test coverage mode {Status}", RunnerId, enabled ? "enabled" : "disabled");

            foreach (var server in _assemblyServers.Values)
            {
                server.Dispose();
            }
            _assemblyServers.Clear();

            DeletePerTestFiles();

            _initializedPerTestFiles.Clear();
            _perTestEpochCounters.Clear();
        }
    }

    /// <summary>
    /// Deletes the coverage and epoch files of every assembly this runner set up for per-test capture.
    /// Both come as one file per mutated assembly the host loaded, named after the path handed out, so
    /// each one is matched by prefix rather than by that exact path.
    /// Callers hold <see cref="_serverLock"/>.
    /// </summary>
    private void DeletePerTestFiles()
    {
        foreach (var assembly in _initializedPerTestFiles)
        {
            foreach (var coverageFilePath in EnumerateCoverageFiles(GetPerTestCoverageFilePath(assembly)))
            {
                DeleteFileIfExists(coverageFilePath);
            }

            var epochFilePath = GetPerTestEpochFilePath(assembly);
            foreach (var relayFilePath in EnumerateEpochRelayFiles(epochFilePath))
            {
                DeleteFileIfExists(relayFilePath);
            }
            DeleteFileIfExists(epochFilePath);
        }
    }

    /// <summary>
    /// Starts an assembly's per-test files from scratch, as for its first test: no relay or coverage
    /// file left by an earlier run or host, and the epoch file back at request 0.
    /// Callers hold <see cref="_serverLock"/>.
    /// </summary>
    private void ResetPerTestFiles(string assembly)
    {
        var epochFilePath = GetPerTestEpochFilePath(assembly);

        // Relays left behind by an earlier run or host would be waited on and never acknowledge, or
        // worse already show this epoch, so clear them before the host creates its own
        foreach (var staleRelayFilePath in EnumerateEpochRelayFiles(epochFilePath))
        {
            DeleteFileIfExists(staleRelayFilePath);
        }
        InitializeEpochFile(epochFilePath);
        foreach (var staleCoverageFilePath in EnumerateCoverageFiles(GetPerTestCoverageFilePath(assembly)))
        {
            DeleteFileIfExists(staleCoverageFilePath);
        }
    }

    private static string SanitizeAssemblyName(string assembly) =>
        $"{Path.GetFileNameWithoutExtension(assembly)}-{(uint)assembly.GetHashCode()}";

    internal string GetPerTestCoverageFilePath(string assembly) =>
        Path.Combine(Path.GetTempPath(), $"stryker-coverage-pt-{_runIdentity}-{SanitizeAssemblyName(assembly)}.txt");

    internal string GetPerTestEpochFilePath(string assembly) =>
        Path.Combine(Path.GetTempPath(), $"stryker-epoch-{_runIdentity}-{SanitizeAssemblyName(assembly)}.txt");

    /// <summary>
    /// Reads coverage data from the coverage files written by the test processes, unioned across all
    /// test assemblies this runner started a server for and, within each of them, across every mutated
    /// assembly the host loaded (see <see cref="EnumerateCoverageFiles"/>).
    /// Returns the covered mutants and static mutants as separate lists.
    /// </summary>
    public (IReadOnlyList<int> CoveredMutants, IReadOnlyList<int> StaticMutants) ReadCoverageData()
    {
        var coveredMutants = new HashSet<int>();
        var staticMutants = new HashSet<int>();

        foreach (var (assembly, handedOutPath) in _coverageFilePaths)
        {
            var (covered, statics) = ReadCoverageForHandedOutPath(handedOutPath, assembly);
            coveredMutants.UnionWith(covered);
            staticMutants.UnionWith(statics);
        }

        return (coveredMutants.ToList(), staticMutants.ToList());
    }

    /// <summary>
    /// Reads the coverage written for one path handed out through STRYKER_COVERAGE_FILE, unioned across
    /// every mutated assembly the test host loaded (see <see cref="EnumerateCoverageFiles"/>).
    /// </summary>
    private (IReadOnlyList<int> CoveredMutants, IReadOnlyList<int> StaticMutants) ReadCoverageForHandedOutPath(
        string handedOutPath, string? assembly = null)
    {
        var coverageFilePaths = EnumerateCoverageFiles(handedOutPath);
        if (coverageFilePaths.Count == 0)
        {
            _logger.LogDebug("{RunnerId}: No coverage file{ForAssembly} found at {Path}",
                RunnerId, assembly is null ? string.Empty : $" for {Path.GetFileName(assembly)}", handedOutPath);
            return (Array.Empty<int>(), Array.Empty<int>());
        }

        var coveredMutants = new HashSet<int>();
        var staticMutants = new HashSet<int>();

        foreach (var coverageFilePath in coverageFilePaths)
        {
            var (covered, statics) = ReadCoverageDataFrom(coverageFilePath, assembly);
            coveredMutants.UnionWith(covered);
            staticMutants.UnionWith(statics);
        }

        return (coveredMutants.ToList(), staticMutants.ToList());
    }

    /// <summary>
    /// Returns the coverage files written for a path handed out by <see cref="GetCoverageFilePath"/> or
    /// <see cref="GetPerTestCoverageFilePath"/>. A test host loads one copy of the injected MutantControl
    /// per mutated assembly, and each copy suffixes the name it was given with its own assembly name so
    /// the copies do not overwrite each other, so a single handed-out path can yield several files.
    /// </summary>
    private IReadOnlyList<string> EnumerateCoverageFiles(string handedOutPath)
    {
        var directory = Path.GetDirectoryName(handedOutPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        var searchPattern = Path.GetFileNameWithoutExtension(handedOutPath) + "*" + Path.GetExtension(handedOutPath);
        try
        {
            return Directory.GetFiles(directory, searchPattern);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to list coverage files matching {Pattern} in {Directory}",
                RunnerId, searchPattern, directory);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Reads coverage data from a single coverage file written by a test process. Shared by the
    /// per-assembly union in <see cref="ReadCoverageData"/> and the single-test read used by
    /// <see cref="RunSingleTestForCoverageInReusedProcessAsync"/>.
    /// </summary>
    private (IReadOnlyList<int> CoveredMutants, IReadOnlyList<int> StaticMutants) ReadCoverageDataFrom(string coverageFilePath, string? assembly = null)
    {
        if (!File.Exists(coverageFilePath))
        {
            _logger.LogDebug("{RunnerId}: Coverage file{ForAssembly} not found at {Path}",
                RunnerId, assembly is null ? string.Empty : $" for {Path.GetFileName(assembly)}", coverageFilePath);
            return (Array.Empty<int>(), Array.Empty<int>());
        }

        try
        {
            var content = File.ReadAllText(coverageFilePath).Trim();
            _logger.LogDebug("{RunnerId}: Read coverage data{ForAssembly}: {Content}",
                RunnerId, assembly is null ? string.Empty : $" for {Path.GetFileName(assembly)}", content);

            if (string.IsNullOrEmpty(content))
            {
                return (Array.Empty<int>(), Array.Empty<int>());
            }

            var parts = content.Split(';');
            var coveredMutants = ParseMutantIds(parts.Length > 0 ? parts[0] : string.Empty);
            var staticMutants = ParseMutantIds(parts.Length > 1 ? parts[1] : string.Empty);

            return (coveredMutants, staticMutants);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to read coverage file at {Path}", RunnerId, coverageFilePath);
            return (Array.Empty<int>(), Array.Empty<int>());
        }
    }

    private static IReadOnlyList<int> ParseMutantIds(string idString)
    {
        if (string.IsNullOrWhiteSpace(idString))
        {
            return Array.Empty<int>();
        }

        return idString
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), out var id) ? id : (int?)null)
            .Where(id => id.HasValue)
            .Select(id => id.Value)
            .ToList();
    }

    private void DeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to delete file at {Path}", RunnerId, path);
        }
    }

    private void DeleteCoverageFiles()
    {
        foreach (var coverageFilePath in _coverageFilePaths.Values.SelectMany(EnumerateCoverageFiles))
        {
            DeleteFileIfExists(coverageFilePath);
        }
    }

    /// <summary>
    /// Creates the 8-byte coverage epoch relay file (see <see cref="MutantControl"/>'s epoch poller) for
    /// an assembly if it doesn't already exist, initialized to request=0/ack=0 to match the poller's
    /// starting state. Idempotent so it is safe to call before every per-test run.
    /// </summary>
    internal void InitializeEpochFile(string epochFilePath)
    {
        if (File.Exists(epochFilePath))
        {
            return;
        }

        try
        {
            using var stream = new FileStream(epochFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            stream.SetLength(8);
            using var mmf = MemoryMappedFile.CreateFromFile(stream, null, 8, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            using var accessor = mmf.CreateViewAccessor(0, 8, MemoryMappedFileAccess.ReadWrite);
            accessor.Write(0, 0);
            accessor.Write(4, 0);
            accessor.Flush();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to initialize coverage epoch file {Path}", RunnerId, epochFilePath);
        }
    }

    internal void WriteEpochRequest(string epochFilePath, int epoch)
    {
        try
        {
            using var stream = new FileStream(epochFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var mmf = MemoryMappedFile.CreateFromFile(stream, null, 8, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            using var accessor = mmf.CreateViewAccessor(0, 8, MemoryMappedFileAccess.ReadWrite);
            accessor.Write(0, epoch);
            accessor.Flush();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to write coverage epoch request to {Path}", RunnerId, epochFilePath);
        }
    }

    /// <summary>
    /// Returns the epoch relay files owned by a test host's copies of the injected MutantControl for a
    /// path handed out through STRYKER_COVERAGE_EPOCH_FILE: one per mutated assembly the host loaded,
    /// named after the handed-out path the same way the coverage files are (see
    /// <see cref="EnumerateCoverageFiles"/>). The handed-out path itself is excluded - no copy relays
    /// through it, so waiting for an ack on it would never return.
    /// </summary>
    private IReadOnlyList<string> EnumerateEpochRelayFiles(string basePath)
    {
        var directory = Path.GetDirectoryName(basePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        var baseFileName = Path.GetFileName(basePath);
        var searchPattern = Path.GetFileNameWithoutExtension(basePath) + "*" + Path.GetExtension(basePath);
        try
        {
            return Directory.GetFiles(directory, searchPattern)
                .Where(path => !string.Equals(Path.GetFileName(path), baseFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{RunnerId}: Failed to list epoch relay files matching {Pattern} in {Directory}",
                RunnerId, searchPattern, directory);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Asks every mutated assembly's relay in the test host to flush the coverage of the test that just
    /// ran, and returns the relays it reached. One request per relay: a host with several mutated
    /// assemblies runs one relay per assembly, each with its own coverage file, and each has to be told
    /// separately. The returned set is what <see cref="WaitForAllEpochAcksAsync"/> then waits for, so
    /// that a relay created after this point is not waited on: it never received the request, so it
    /// could never acknowledge it, and its coverage is flushed on the next epoch instead.
    /// </summary>
    internal IReadOnlyList<string> BroadcastEpochRequest(string basePath, int epoch)
    {
        // Keep the handed-out path in step so a relay that attaches to it later starts from this epoch
        WriteEpochRequest(basePath, epoch);

        var relayFilePaths = EnumerateEpochRelayFiles(basePath);
        foreach (var relayFilePath in relayFilePaths)
        {
            WriteEpochRequest(relayFilePath, epoch);
        }

        return relayFilePaths;
    }

    /// <summary>
    /// Waits until every relay the request reached has acknowledged the epoch, which is when all of the
    /// coverage for that test is on disk. Waiting for a single ack would let the coverage files be read
    /// while another mutated assembly's relay has not flushed yet, attributing that assembly's coverage
    /// to the next test.
    /// </summary>
    internal async Task<bool> WaitForAllEpochAcksAsync(
        IReadOnlyList<string> relayFilePaths, int expectedEpoch, TimeSpan timeout)
    {
        if (relayFilePaths.Count == 0)
        {
            // The test touched no mutated code, so no relay exists and there is nothing to flush
            _logger.LogDebug("{RunnerId}: No coverage epoch relay to wait for", RunnerId);
            return true;
        }

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (relayFilePaths.All(path => TryReadEpochAck(path, out var ack) && ack == expectedEpoch))
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    internal static bool TryReadEpochAck(string epochFilePath, out int ack)
    {
        ack = -1;
        if (!File.Exists(epochFilePath))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(epochFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var mmf = MemoryMappedFile.CreateFromFile(stream, null, 8, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            using var accessor = mmf.CreateViewAccessor(0, 8, MemoryMappedFileAccess.Read);
            ack = accessor.ReadInt32(4);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<bool> WaitForEpochAckAsync(string epochFilePath, int expectedEpoch, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (TryReadEpochAck(epochFilePath, out var ack) && ack == expectedEpoch)
            {
                return true;
            }
            await Task.Delay(1).ConfigureAwait(false);
        }

        return TryReadEpochAck(epochFilePath, out var finalAck) && finalAck == expectedEpoch;
    }

    /// <summary>
    /// Captures coverage for a single test without restarting the test host: runs the test on the
    /// (possibly already warm) server for its assembly, then asks the injected <see cref="MutantControl"/>'s
    /// background epoch relay to flush what that test covered and reset for the next one. Used for the
    /// "perTest" coverage mode; see MutantControl's epoch poller for the other side of this handshake.
    /// </summary>
    internal virtual async Task<ICoverageRunResult> RunSingleTestForCoverageInReusedProcessAsync(
        string assembly, TestNode test, string testId)
    {
        var coverageFilePath = GetPerTestCoverageFilePath(assembly);
        var epochFilePath = GetPerTestEpochFilePath(assembly);

        lock (_serverLock)
        {
            if (_initializedPerTestFiles.Add(assembly))
            {
                ResetPerTestFiles(assembly);
            }
        }

        // A crashed test host tears down the RPC connection mid-request (rather than timing out), the
        // same failure mode RunAssemblyTestsInternalAsync already retries once for. Without discarding
        // the dead server here, every later test on this runner+assembly would keep trying to reuse it
        // and fail too; retrying once on a freshly started server recovers this test's real coverage
        // instead of settling for Dubious on the first hiccup.
        const int maxRunAttempts = 2;
        Exception? lastRunException = null;

        for (var attempt = 1; attempt <= maxRunAttempts; attempt++)
        {
            try
            {
                var server = await GetOrCreateServerAsync(assembly).ConfigureAwait(false);
                var coverage = await RunTestAndRelayCoverageAsync(server, assembly, test, testId).ConfigureAwait(false);
                if (coverage is null)
                {
                    return CoverageRunResult.Create(testId, CoverageConfidence.Dubious,
                        Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());
                }

                var (covered, staticMutants) = coverage.Value;
                await FindCoverageThatDependsOnTheHostAsync(server, assembly, test, testId, covered).ConfigureAwait(false);
                return CoverageRunResult.Create(testId, CoverageConfidence.Normal, covered, staticMutants, Array.Empty<int>());
            }
            catch (Exception ex)
            {
                lastRunException = ex;
                _logger.LogDebug(ex,
                    "{RunnerId}: Per-test coverage capture for {TestId} failed on attempt {Attempt}/{MaxAttempts}; discarding crashed server",
                    RunnerId, testId, attempt, maxRunAttempts);

                // The server most likely crashed; drop it so the next attempt (or the next test on this
                // runner) starts a fresh one instead of reusing a dead RPC connection.
                await DiscardServerAsync(assembly).ConfigureAwait(false);
            }
        }

        _logger.LogWarning(lastRunException,
            "{RunnerId}: Failed to capture per-test coverage for {TestId} after {MaxAttempts} attempts",
            RunnerId, testId, maxRunAttempts);
        return CoverageRunResult.Create(testId, CoverageConfidence.Dubious,
            Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());
    }

    /// <summary>
    /// Runs one test on a warm host, then has the injected <see cref="MutantControl"/> flush what the test covered.
    /// </summary>
    /// <returns>The covered and static mutants, or null when the test timed out or the host did not answer.</returns>
    private async Task<(IReadOnlyList<int> Covered, IReadOnlyList<int> StaticMutants)?> RunTestAndRelayCoverageAsync(
        AssemblyTestServer server, string assembly, TestNode test, string testId)
    {
        var (updates, timedOut) = await server.RunTestsAsync(new[] { test }, CalculateSingleTestTimeout(test)).ConfigureAwait(false);
        if (timedOut)
        {
            _logger.LogWarning(
                "{RunnerId}: Test run timed out while capturing per-test coverage for {TestId}; marking as Dubious",
                RunnerId, testId);
            await DiscardServerAsync(assembly).ConfigureAwait(false);
            return null;
        }

        RecordFailureDuringCoverage(updates, test, testId);

        var epochFilePath = GetPerTestEpochFilePath(assembly);
        int epoch;
        lock (_serverLock)
        {
            _perTestEpochCounters.TryGetValue(assembly, out var current);
            epoch = current + 1;
            _perTestEpochCounters[assembly] = epoch;
        }

        var requestedRelays = BroadcastEpochRequest(epochFilePath, epoch);

        var acked = await WaitForAllEpochAcksAsync(requestedRelays, epoch, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (!acked)
        {
            _logger.LogWarning(
                "{RunnerId}: Timed out waiting for coverage relay ack for test {TestId}; marking as Dubious",
                RunnerId, testId);
            return null;
        }

        return ReadCoverageForHandedOutPath(GetPerTestCoverageFilePath(assembly));
    }

    /// <summary>
    /// Runs a test a second time when it is the first on its host to cover a mutant, to find the mutants it covers
    /// once per process only. See <see cref="OncePerProcessCoverage"/>.
    /// </summary>
    private async Task FindCoverageThatDependsOnTheHostAsync(
        AssemblyTestServer server, string assembly, TestNode test, string testId, IReadOnlyList<int> covered)
    {
        var coverage = OncePerProcessCoverageOf(assembly);
        var firstSeen = coverage.FirstSeenOn(server, covered);
        if (firstSeen.Count == 0)
        {
            return;
        }

        IReadOnlyList<int>? coveredAgain = null;
        try
        {
            coveredAgain = (await RunTestAndRelayCoverageAsync(server, assembly, test, testId).ConfigureAwait(false))?.Covered;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{RunnerId}: The second run of {TestId} failed; discarding crashed server", RunnerId, testId);
            await DiscardServerAsync(assembly).ConfigureAwait(false);
        }

        coverage.Repeated(firstSeen, coveredAgain);
    }

    private void RecordFailureDuringCoverage(IEnumerable<TestNodeUpdate> updates, TestNode test, string testId)
    {
        if (updates.Any(update => update.Node.Uid == test.Uid && TestNodeStates.IsFailure(update.Node.ExecutionState)))
        {
            RecordTestFailedDuringCoverage(testId);
        }
    }

    /// <summary>
    /// Captures coverage for a single test with full process isolation: the test host is discarded and
    /// restarted before the test runs and stopped again right after, so no static state or coverage from
    /// another test can leak in. That is what lets the result be trusted with
    /// <see cref="CoverageConfidence.Exact"/> - unlike the reused-process "perTest" capture in
    /// <see cref="RunSingleTestForCoverageInReusedProcessAsync"/>, which can only ever report
    /// <see cref="CoverageConfidence.Normal"/> since other tests may have already touched shared state
    /// on the same warm process. Static-mutant tagging is dropped here (an empty array is passed to
    /// <see cref="CoverageRunResult.Create"/>), mirroring VsTestRunnerPool's per-isolated-test handling:
    /// that tagging exists to protect mutants that might only be covered via static state left over from
    /// another test, and true process isolation already rules that out.
    /// </summary>
    internal virtual async Task<ICoverageRunResult> RunSingleTestForCoverageInIsolatedProcessAsync(
        string assembly, TestNode test, string testId)
    {
        var coverageFilePath = GetCoverageFilePath(assembly);

        try
        {
            // Discard any server left over from a previous isolated test (or another mode) so this
            // test starts in a fresh process rather than one that already ran other code.
            await DiscardServerAsync(assembly).ConfigureAwait(false);

            // Clear what an earlier test left on disk. Coverage files are written per mutated assembly,
            // so a host that does not load one of them never rewrites its file, and reading it would
            // credit this test with the earlier one's coverage - at Exact confidence, which the pool
            // trusts enough to drop mutants no test covers. A single shared file gave this for free,
            // since every host rewrote it whole.
            foreach (var staleCoverageFilePath in EnumerateCoverageFiles(coverageFilePath))
            {
                DeleteFileIfExists(staleCoverageFilePath);
            }

            var server = await GetOrCreateServerAsync(assembly).ConfigureAwait(false);
            var (updates, timedOut) = await server.RunTestsAsync(new[] { test }, CalculateSingleTestTimeout(test)).ConfigureAwait(false);
            if (timedOut)
            {
                _logger.LogWarning(
                    "{RunnerId}: Test run timed out while capturing isolated coverage for {TestId}; marking as Dubious",
                    RunnerId, testId);
                await DiscardServerAsync(assembly).ConfigureAwait(false);
                return CoverageRunResult.Create(testId, CoverageConfidence.Dubious,
                    Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());
            }

            RecordFailureDuringCoverage(updates, test, testId);

            // Stop gracefully (not force) so the injected MutantControl's ProcessExit handler flushes
            // this test's (and only this test's) coverage to file before the process goes away.
            await server.StopAsync().ConfigureAwait(false);

            var (covered, _) = ReadCoverageForHandedOutPath(coverageFilePath, assembly);
            return CoverageRunResult.Create(testId, CoverageConfidence.Exact, covered, Array.Empty<int>(), Array.Empty<int>());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "{RunnerId}: Failed to capture isolated coverage for {TestId}; marking as Dubious",
                RunnerId, testId);

            await DiscardServerAsync(assembly).ConfigureAwait(false);
            return CoverageRunResult.Create(testId, CoverageConfidence.Dubious,
                Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());
        }
    }

    internal async Task<AssemblyTestServer> GetOrCreateServerAsync(string assembly)
    {
        AssemblyTestServer? deadServer = null;
        lock (_serverLock)
        {
            if (_assemblyServers.TryGetValue(assembly, out var existing))
            {
                if (existing.IsAlive)
                {
                    return existing;
                }

                // The server process is no longer alive (e.g. it crashed during a previous run).
                // Drop it so a fresh server is started rather than reusing a dead RPC connection,
                // which would fail every subsequent test run instantly.
                _logger.LogDebug("{RunnerId}: Test server for {Assembly} is no longer alive; recreating", RunnerId, assembly);
                _assemblyServers.Remove(assembly);
                deadServer = existing;
            }
        }

        if (deadServer is not null)
        {
            await deadServer.StopAsync(force: true).ConfigureAwait(false);
        }

        // A host that replaces a discarded or dead one must not inherit its relays: they are named per
        // mutated assembly, not per process, and the new host only starts a poller for an assembly once
        // that assembly's mutated code runs. Left in place, every later per-test capture would wait on a
        // relay nobody acknowledges and come back Dubious, so start the files over for the new host.
        lock (_serverLock)
        {
            if (_initializedPerTestFiles.Contains(assembly))
            {
                ResetPerTestFiles(assembly);
                _perTestEpochCounters.Remove(assembly);
            }
        }

        var environmentVariables = BuildEnvironmentVariables(assembly);
        var server = new AssemblyTestServer(assembly, environmentVariables, _logger, RunnerId, _options, ConnectionFactory);

        var started = await server.StartAsync().ConfigureAwait(false);
        if (!started)
        {
            throw new InvalidOperationException($"Failed to start test server for {assembly}");
        }

        lock (_serverLock)
        {
            _assemblyServers[assembly] = server;
        }

        return server;
    }

    /// <summary>
    /// Stops and removes the server for the given assembly so the next run starts a fresh one.
    /// </summary>
    /// <param name="assembly">The test assembly the server runs.</param>
    /// <param name="force">Kills the host and every process it started. Needed when the host crashed or hangs. A
    /// healthy host has to exit by itself: a process it started can be a service that other test hosts are using,
    /// such as a database server that starts on first use, and killing it fails their tests whatever the mutant.</param>
    private async Task DiscardServerAsync(string assembly, bool force = true)
    {
        AssemblyTestServer? server;
        lock (_serverLock)
        {
            _assemblyServers.TryGetValue(assembly, out server);
            _assemblyServers.Remove(assembly);
        }

        if (server is not null)
        {
            await server.StopAsync(force).ConfigureAwait(false);
        }
    }

    private async Task<bool> DiscoverTestsInternalAsync(string assembly)
    {
        try
        {
            var server = await GetOrCreateServerAsync(assembly).ConfigureAwait(false);
            var tests = await server.DiscoverTestsAsync().ConfigureAwait(false);
            var filter = GetStrykerSideFilter(assembly);
            if (filter is not null)
            {
                var discoveredCount = tests.Count;
                tests = tests.Where(filter.Matches).ToList();
                _logger.LogDebug("{RunnerId}: test-case-filter selected {SelectedCount} of {DiscoveredCount} tests in {Assembly}",
                    RunnerId, tests.Count, discoveredCount, assembly);
            }

            lock (_discoveryLock)
            {
                _testsByAssembly[assembly] = tests;

                foreach (var test in tests.Where(t => !_testDescriptions.ContainsKey(t.Uid)))
                {
                    var mtpTestDescription = new MtpTestDescription(test);
                    _testDescriptions[test.Uid] = mtpTestDescription;
                    _testSet.RegisterTest(mtpTestDescription.Description);
                }
            }

            _logger.LogDebug("{RunnerId}: Discovered {TestCount} tests in {Assembly}", RunnerId, tests.Count, assembly);
            return tests.Count > 0;
        }
        catch (Exception ex) when (ex is not InputException && ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "{RunnerId}: Failed to discover tests in {Assembly}", RunnerId, assembly);
            throw new InputException($"Test discovery failed for assembly '{assembly}'.", ex.Message);
        }
    }

    /// <summary>
    /// Returns the filter Stryker applies to the discovered tests of <paramref name="assembly"/>, or null
    /// when no test-case-filter is configured or the test application applies it through '--filter'.
    /// </summary>
    internal TestCaseFilterExpression? GetStrykerSideFilter(string assembly)
    {
        var filter = _options?.TestCaseFilter;
        if (string.IsNullOrWhiteSpace(filter) || SupportsNativeTestCaseFilter(assembly))
        {
            return null;
        }

        return _strykerSideFilter ??= TestCaseFilterExpression.Parse(filter);
    }

    internal List<TestNode>? GetDiscoveredTests(string assembly)
    {
        lock (_discoveryLock)
        {
            return _testsByAssembly.TryGetValue(assembly, out var tests) ? tests : null;
        }
    }

    internal TimeSpan? CalculateAssemblyTimeout(List<TestNode> discoveredTests, ITimeoutValueCalculator timeoutCalc, string assembly)
    {
        // The budget is the time the whole assembly took in the initial run, whichever tests this run holds.
        // A mutant runs on a test host of its own, which pays again for what the tests share: the host starting,
        // and every fixture or application the tests build once per process. A test's initial run time is its
        // share of the whole run, so the sum over the tests of a run leaves most of that cost out, and the run
        // would time out with nothing wrong. A timeout counts as a detected mutant, so it must not be an artifact.
        int estimatedTimeMs;
        lock (_discoveryLock)
        {
            estimatedTimeMs = (int)discoveredTests.Sum(t =>
                _testDescriptions.TryGetValue(t.Uid, out var desc) ? desc.InitialRunTime.TotalMilliseconds : 0);
        }

        var timeoutMs = timeoutCalc.CalculateTimeoutValue(estimatedTimeMs);
        _logger.LogDebug("{RunnerId}: Using {TimeoutMs} ms as test run timeout for {Assembly}",
            RunnerId, timeoutMs, Path.GetFileName(assembly));

        return TimeSpan.FromMilliseconds(timeoutMs);
    }

    // Coverage capture has no ITimeoutValueCalculator of its own (CaptureCoverage isn't handed one),
    // so a single test's own initial run time is used instead, with the same 1.5x margin the assembly
    // timeout above uses. The floor guards fast tests, whose RPC/JIT overhead dwarfs their measured
    // duration - without it, a well-behaved test could be flagged as timed out before it even had a
    // chance to run.
    private static readonly TimeSpan _minimumSingleTestCoverageTimeout = TimeSpan.FromSeconds(30);
    private const double SingleTestCoverageTimeoutRatio = 1.5;

    internal TimeSpan CalculateSingleTestTimeout(TestNode test)
    {
        var additionalTimeout = TimeSpan.FromMilliseconds(_options?.AdditionalTimeout ?? 0);
        var estimatedRunTime = _testDescriptions.TryGetValue(test.Uid, out var description)
            ? description.InitialRunTime
            : TimeSpan.Zero;

        var calculated = (estimatedRunTime * SingleTestCoverageTimeoutRatio) + additionalTimeout;
        return calculated > _minimumSingleTestCoverageTimeout ? calculated : _minimumSingleTestCoverageTimeout;
    }

    internal async Task HandleAssemblyTimeoutAsync(string assembly, List<TestNode> discoveredTests, List<string> allTimedOutTests)
    {
        _logger.LogDebug("{RunnerId}: Test run timed out for {Assembly}", RunnerId, Path.GetFileName(assembly));

        allTimedOutTests.AddRange(discoveredTests.Select(t => t.Uid));

        AssemblyTestServer? server;
        lock (_serverLock)
        {
            _assemblyServers.TryGetValue(assembly, out server);
        }

        if (server is not null)
        {
            _logger.LogDebug("{RunnerId}: Restarting test server for {Assembly} after timeout", RunnerId, Path.GetFileName(assembly));
            try
            {
                await server.RestartAsync(force: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "{RunnerId}: Failed to restart test server for {Assembly} after timeout. Creating a new server on next use.", RunnerId, Path.GetFileName(assembly));
                lock (_serverLock)
                {
                    _assemblyServers.Remove(assembly);
                }
            }
        }
    }

    private sealed class TestRunAccumulator
    {
        private readonly List<string> _executedTests = [];
        private readonly List<string> _failedTests = [];
        private readonly List<string> _messages = [];
        private readonly List<string> _errorMessages = [];
        private int _totalDiscoveredTests;
        private int _totalExecutedTests;

        public List<string> TimedOutTests { get; } = [];
        public bool HasTimeout { get; set; }
        public bool HasError { get; private set; }
        public TimeSpan TotalDuration { get; private set; }

        public void Aggregate(TestRunResult result, List<TestNode>? discoveredTests)
        {
            // A crash sentinel (FailingTests == EveryTest, produced only by the TestRunResult(false)
            // path when an assembly run crashes) must NOT be folded into the executed/failed sets:
            // EveryTest.GetIdentifiers() is empty, so doing so would record "every test ran, none
            // failed" and report otherwise-untested mutants as Survived. Flag it as an error instead;
            // RunAllTestsAsync then returns a RuntimeError result so the affected mutants are
            // classified as RuntimeError (excluded from the score) rather than Survived or Killed.
            if (result.FailingTests.IsEveryTest)
            {
                HasError = true;
                if (!string.IsNullOrWhiteSpace(result.ResultMessage))
                {
                    _errorMessages.Add(result.ResultMessage);
                }
                TotalDuration += result.Duration;
                return;
            }

            if (result.ExecutedTests.IsEveryTest)
            {
                // "Every test" is scoped to one assembly, but this accumulator spans all of them, so the
                // identifiers have to be recorded and not just counted. Counting alone loses which tests
                // ran, and with a test filter active the aggregate count stays below the total discovered
                // count, so BuildExecutedTests cannot collapse back to EveryTest either: the mutant's
                // assessing tests would not be included in the ran set and it would stay Pending.
                _executedTests.AddRange(discoveredTests?.Select(t => t.Uid) ?? []);
                _totalExecutedTests += discoveredTests?.Count ?? 0;
            }
            else
            {
                var executedIds = result.ExecutedTests.GetIdentifiers().ToList();
                _executedTests.AddRange(executedIds);
                _totalExecutedTests += executedIds.Count;
            }

            _failedTests.AddRange(result.FailingTests.GetIdentifiers());
            TotalDuration += result.Duration;
            _messages.AddRange(result.Messages ?? []);

            if (!string.IsNullOrWhiteSpace(result.ResultMessage))
            {
                _errorMessages.Add(result.ResultMessage);
            }
        }

        public void AddDiscoveredCount(int count) => _totalDiscoveredTests += count;

        public ITestIdentifiers BuildExecutedTests() =>
            _totalDiscoveredTests > 0 && _totalExecutedTests >= _totalDiscoveredTests
                ? TestIdentifierList.EveryTest()
                : new WrappedIdentifierEnumeration(_executedTests);

        public ITestIdentifiers BuildFailedTests() => new WrappedIdentifierEnumeration(_failedTests);

        public ITestIdentifiers BuildTimedOutTests() => new WrappedIdentifierEnumeration(TimedOutTests);

        public string BuildErrorMessage() => string.Join(Environment.NewLine, _errorMessages);

        public IEnumerable<string> Messages => _messages;
    }

    /// <summary>
    /// Builds a filter restricting a test run to the tests that can actually kill the given mutant(s)
    /// (<see cref="IMutant.AssessingTests"/>), so a covered mutant is tested against its covering tests
    /// only instead of the whole suite. Returns <c>null</c> (run every test) when <paramref name="mutants"/>
    /// is null/empty (initial/coverage runs), when a mutant is missing coverage data (defensive fallback),
    /// or when any mutant must be tested against every test (e.g. static mutants).
    /// </summary>
    internal static Func<TestNode, bool>? BuildTestUidFilter(IReadOnlyList<IMutant>? mutants)
    {
        if (mutants is null || mutants.Count == 0)
        {
            return null;
        }

        if (mutants.Any(m => m.AssessingTests is null || m.AssessingTests.IsEveryTest))
        {
            return null;
        }

        var testIds = new HashSet<string>(mutants.SelectMany(m => m.AssessingTests.GetIdentifiers()));
        return testIds.Count == 0 ? null : node => testIds.Contains(node.Uid);
    }

    internal async Task<ITestRunResult> RunAllTestsAsync(
        IReadOnlyList<string> assemblies,
        int mutantId,
        IReadOnlyList<IMutant>? mutants,
        TestUpdateHandler? update,
        ITimeoutValueCalculator? timeoutCalc = null)
    {
        try
        {
            WriteMutantIdToFile(mutantId);

            var testUidFilter = BuildTestUidFilter(mutants);
            var accumulator = new TestRunAccumulator();

            foreach (var assembly in assemblies)
            {
                var (result, timedOut, discoveredTests) = await RunAssemblyTestsAsync(assembly, timeoutCalc, mutants, testUidFilter).ConfigureAwait(false);

                if (discoveredTests is not null)
                {
                    accumulator.AddDiscoveredCount(discoveredTests.Count);

                    if (timedOut)
                    {
                        accumulator.HasTimeout = true;
                        await HandleAssemblyTimeoutAsync(assembly, discoveredTests, accumulator.TimedOutTests).ConfigureAwait(false);
                    }
                }

                if (result is not null)
                {
                    accumulator.Aggregate(result, discoveredTests);
                }
            }

            var executedTests = accumulator.BuildExecutedTests();
            var failedTestIds = WithoutTestsFailingWithoutMutation(accumulator.BuildFailedTests(), mutants);
            var timedOutTestIds = accumulator.BuildTimedOutTests();

            IEnumerable<MtpTestDescription> testDescriptionValues;
            lock (_discoveryLock)
            {
                testDescriptionValues = _testDescriptions.Values.ToList();
            }

            if (update is not null && mutants is not null)
            {
                update.Invoke(mutants, failedTestIds, executedTests, timedOutTestIds);
            }

            if (accumulator.HasError)
            {
                // The test host crashed (e.g. a mutation caused a fatal fault). Signal a runtime error
                // so the affected mutants are classified as RuntimeError (excluded from the score)
                // rather than reported as survived or logged as a test failure.
                _logger.LogDebug("{RunnerId}: A test host crashed during this run; reporting a runtime error for the affected mutant(s).", RunnerId);
                return TestRunResult.RuntimeError(
                    testDescriptionValues,
                    executedTests,
                    failedTestIds,
                    timedOutTestIds,
                    accumulator.BuildErrorMessage(),
                    accumulator.Messages,
                    accumulator.TotalDuration);
            }

            if (accumulator.HasTimeout)
            {
                return TestRunResult.TimedOut(
                    testDescriptionValues,
                    executedTests,
                    failedTestIds,
                    timedOutTestIds,
                    accumulator.BuildErrorMessage(),
                    accumulator.Messages,
                    accumulator.TotalDuration);
            }

            return new TestRunResult(
                testDescriptionValues,
                executedTests,
                failedTestIds,
                timedOutTestIds,
                accumulator.BuildErrorMessage(),
                accumulator.Messages,
                accumulator.TotalDuration);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{RunnerId}: Failed to run tests for mutant ID {MutantId}", RunnerId, mutantId);
            return new TestRunResult(false, ex.Message);
        }
    }

    private ITestIdentifiers WithoutTestsFailingWithoutMutation(ITestIdentifiers failedTests, IReadOnlyList<IMutant>? mutants) =>
        mutants is null || _testsFailingWithoutMutation.Count == 0 || failedTests.IsEveryTest
            ? failedTests
            : new TestIdentifierList(failedTests.GetIdentifiers().Where(test => !_testsFailingWithoutMutation.Contains(test)));

    internal virtual async Task<(TestRunResult? Result, bool TimedOut, List<TestNode>? DiscoveredTests)> RunAssemblyTestsAsync(
        string assembly,
        ITimeoutValueCalculator? timeoutCalc,
        IReadOnlyList<IMutant>? mutants = null,
        Func<TestNode, bool>? testUidFilter = null)
    {
        if (!File.Exists(assembly))
        {
            return (null, false, null);
        }

        var discoveredTests = GetDiscoveredTests(assembly);
        var anyCoveringTests = testUidFilter is not null && discoveredTests is not null && !discoveredTests.Any(testUidFilter);

        // When no tests in this assembly cover the mutant(s) under test, skip the assembly entirely.
        if (anyCoveringTests)
        {
            _logger.LogDebug("{RunnerId}: No test in {Assembly} covers the mutant(s) under test; skipping this assembly",
                RunnerId, Path.GetFileName(assembly));
            return (null, false, null);
        }

        TimeSpan? timeout = null;
        if (timeoutCalc is not null && discoveredTests is not null)
        {
            timeout = CalculateAssemblyTimeout(discoveredTests, timeoutCalc, assembly);
        }

        var (testResults, timedOut) = await RunAssemblyTestsInternalAsync(assembly, testUidFilter, timeout, onFreshHost: mutants is not null).ConfigureAwait(false);

        return (testResults as TestRunResult, timedOut, discoveredTests);
    }

    /// <summary>
    /// Runs the given tests of an assembly on a fresh test host with no mutation active, and gives the ones that
    /// do not pass there. A mutant is tested on such a host, so these tests would fail whatever the mutant.
    /// </summary>
    /// <returns>The tests that failed or did not run to the end. All of them when the host itself failed.</returns>
    internal virtual async Task<IReadOnlyCollection<string>> FindTestsFailingOnFreshHostAsync(string assembly, IReadOnlySet<string> tests)
    {
        WriteMutantIdToFile(-1);
        TimeSpan initialRunOfAssembly;
        lock (_discoveryLock)
        {
            initialRunOfAssembly = TimeSpan.FromTicks((GetDiscoveredTests(assembly) ?? [])
                .Sum(test => _testDescriptions.TryGetValue(test.Uid, out var description) ? description.InitialRunTime.Ticks : 0));
        }

        // as for a mutant, the budget is the whole assembly's: the fresh host pays again for what the tests share
        var timeout = (initialRunOfAssembly * SingleTestCoverageTimeoutRatio) + _minimumSingleTestCoverageTimeout;
        var (result, timedOut) = await RunAssemblyTestsInternalAsync(
            assembly, test => tests.Contains(test.Uid), timeout, onFreshHost: true).ConfigureAwait(false);
        if (timedOut || result.FailingTests.IsEveryTest)
        {
            return tests;
        }

        var failed = result.FailingTests.GetIdentifiers().ToHashSet();
        var ran = result.ExecutedTests.IsEveryTest ? tests : result.ExecutedTests.GetIdentifiers().ToHashSet();
        return tests.Where(test => failed.Contains(test) || !ran.Contains(test)).ToList();
    }

    /// <summary>
    /// Runs the tests of an assembly, on a test host of its own when a mutant is under test.
    /// </summary>
    /// <remarks>
    /// A host that ran tests before carries their state, and a mutant can not be judged on it. Code that runs once
    /// per process, such as the start of an application a test library caches, ran before the mutant became active,
    /// so a mutant in that code would change nothing and survive. A mutant that breaks such code leaves the broken
    /// state behind, and the mutants tested after it on the same host would all be killed by it.
    /// </remarks>
    internal async Task<(ITestRunResult Result, bool TimedOut)> RunAssemblyTestsInternalAsync(
        string assembly,
        Func<TestNode, bool>? testUidFilter,
        TimeSpan? timeout = null,
        bool onFreshHost = false)
    {
        if (!onFreshHost)
        {
            return await RunAssemblyTestsOnHostAsync(assembly, testUidFilter, timeout).ConfigureAwait(false);
        }

        await DiscardServerAsync(assembly, force: false).ConfigureAwait(false);
        var completed = false;
        try
        {
            var run = await RunAssemblyTestsOnHostAsync(assembly, testUidFilter, timeout).ConfigureAwait(false);
            completed = !run.TimedOut;
            return run;
        }
        finally
        {
            // a timed out run left tests behind that only a kill ends
            await DiscardServerAsync(assembly, force: !completed).ConfigureAwait(false);
        }
    }

    private async Task<(ITestRunResult Result, bool TimedOut)> RunAssemblyTestsOnHostAsync(
        string assembly,
        Func<TestNode, bool>? testUidFilter,
        TimeSpan? timeout)
    {
        // A crashed test host tears down the RPC connection, so the run throws (rather than timing out).
        // Retry once on a freshly started server: a crash caused by a *previous* mutant then self-heals
        // for the current mutant instead of corrupting its result.
        const int maxRunAttempts = 2;
        Exception? lastRunException = null;

        for (var attempt = 1; attempt <= maxRunAttempts; attempt++)
        {
            AssemblyTestServer server;
            try
            {
                // Get or create the server for this assembly (reuses an existing, live server)
                server = await GetOrCreateServerAsync(assembly).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The server could not be started at all; retrying immediately would not help.
                return (new TestRunResult(false, ex.Message), false);
            }

            var startTime = DateTime.UtcNow;
            try
            {
                List<TestNode>? tests = null;
                lock (_discoveryLock)
                {
                    if (_testsByAssembly.TryGetValue(assembly, out var assemblyTests))
                    {
                        tests = assemblyTests;
                    }
                }

                if (tests is not { Count: > 0 } && GetStrykerSideFilter(assembly) is not null)
                {
                    // Without a test list the host would run every test, ignoring the test-case-filter.
                    // An empty list means nothing in this assembly matched, so there is nothing to run.
                    return tests is null
                        ? (new TestRunResult(false, $"No discovered tests for {Path.GetFileName(assembly)}; refusing to run tests outside the test-case-filter."), false)
                        : (BuildTestRunResult([], 0, TimeSpan.Zero), false);
                }

                var testsToRun = tests?.Where(t => testUidFilter is null || testUidFilter(t)).ToArray();

                var (testResults, timedOut) = await server.RunTestsAsync(testsToRun, timeout).ConfigureAwait(false);

                var duration = DateTime.UtcNow - startTime;
                var result = BuildTestRunResult(testResults, tests?.Count ?? 0, duration);

                return (result, timedOut);
            }
            catch (Exception ex)
            {
                lastRunException = ex;
                _logger.LogDebug(ex, "{RunnerId}: Test run for {Assembly} failed on attempt {Attempt}/{MaxAttempts}; discarding crashed server",
                    RunnerId, Path.GetFileName(assembly), attempt, maxRunAttempts);

                // The server most likely crashed; drop it so the next attempt starts a fresh one.
                await DiscardServerAsync(assembly).ConfigureAwait(false);
            }
        }

        // Every attempt failed. Return the crash sentinel; the accumulator recognises it and flags the
        // run as crashed, so the affected mutants are reported as RuntimeError rather than Survived.
        return (new TestRunResult(false, lastRunException!.Message), false);
    }

    /// <summary>
    /// Maps a list of <see cref="TestNodeUpdate"/>s returned by the MTP server
    /// to a <see cref="TestRunResult"/>. Exposed for unit testing.
    /// </summary>
    /// <remarks>
    /// Classification of execution states goes through <see cref="TestNodeStates"/>
    /// so that failure attribution (the bug this adapter originally had) stays in
    /// one place:
    /// <list type="bullet">
    ///   <item><description><c>failed</c>/<c>error</c>/<c>cancelled</c> → failing tests (mutant killed)</description></item>
    ///   <item><description><c>timed-out</c> → timed-out tests (mutant timeout)</description></item>
    ///   <item><description><c>passed</c>/<c>skipped</c> → executed but neither failing nor timed-out</description></item>
    ///   <item><description><c>in-progress</c>/<c>discovered</c> → excluded from executed tests</description></item>
    /// </list>
    /// </remarks>
    internal TestRunResult BuildTestRunResult(
        IReadOnlyCollection<TestNodeUpdate> testResults,
        int totalDiscoveredTests,
        TimeSpan duration)
    {
        var finishedTests = testResults
            .Where(x => TestNodeStates.IsFinished(x.Node.ExecutionState))
            .ToList();

        var failedTests = finishedTests
            .Where(x => TestNodeStates.IsFailure(x.Node.ExecutionState))
            .Select(x => x.Node.Uid)
            .ToList();

        var timedOutTests = finishedTests
            .Where(x => TestNodeStates.IsTimeout(x.Node.ExecutionState))
            .Select(x => x.Node.Uid)
            .ToList();

        lock (_discoveryLock)
        {
            // use the suite average when an adapter omits the test duration
            var perTestDuration = finishedTests.Count > 0
                ? TimeSpan.FromTicks(duration.Ticks / finishedTests.Count)
                : TimeSpan.Zero;

            foreach (var unexpectedTest in finishedTests.Where(tr => !_testDescriptions.ContainsKey(tr.Node.Uid)))
            {
                if (_reportedUnexpectedTests.Add(unexpectedTest.Node.Uid))
                {
                    _logger.LogWarning(
                        "{RunnerId}: Test run encountered an unexpected test case ({DisplayName}) that was not found during discovery, mutation tests may be inaccurate. Disable coverage analysis if you have doubts.",
                        RunnerId, unexpectedTest.Node.DisplayName);
                }
            }

            foreach (var testResult in finishedTests.Where(tr => _testDescriptions.ContainsKey(tr.Node.Uid)))
            {
                var testDescription = _testDescriptions[testResult.Node.Uid];
                var testDuration = testResult.Node.DurationMilliseconds is { } milliseconds
                    && milliseconds >= 0 && double.IsFinite(milliseconds)
                    ? TimeSpan.FromMilliseconds(milliseconds)
                    : perTestDuration;
                testDescription.RegisterInitialTestResult(new MtpTestResult(testDuration));
            }
        }

        var errorMessagesStr = string.Join(Environment.NewLine,
            finishedTests
                .Where(x => TestNodeStates.IsFailure(x.Node.ExecutionState)
                         || TestNodeStates.IsTimeout(x.Node.ExecutionState))
                .Select(x => DescribeFailure(x.Node)));

        var messages = finishedTests.Select(x =>
            $"{x.Node.DisplayName}{Environment.NewLine}{Environment.NewLine}State: {x.Node.ExecutionState}");

        var executedTestCount = finishedTests.Count;
        var executedTests = totalDiscoveredTests > 0 && executedTestCount >= totalDiscoveredTests
            ? TestIdentifierList.EveryTest()
            : new TestIdentifierList(finishedTests.Select(x => x.Node.Uid));

        var failedTestIds = new WrappedIdentifierEnumeration(failedTests);
        ITestIdentifiers timedOutTestIds = timedOutTests.Count == 0
            ? TestIdentifierList.NoTest()
            : new WrappedIdentifierEnumeration(timedOutTests);

        IEnumerable<MtpTestDescription> testDescriptionValues;
        lock (_discoveryLock)
        {
            testDescriptionValues = _testDescriptions.Values.ToList();
        }

        return new TestRunResult(
            testDescriptionValues,
            executedTests,
            failedTestIds,
            timedOutTestIds,
            errorMessagesStr,
            messages,
            duration);
    }

    private static string DescribeFailure(TestNode node)
    {
        var lines = new List<string> { $"{node.DisplayName}{Environment.NewLine}{Environment.NewLine}State: {node.ExecutionState}" };
        if (!string.IsNullOrWhiteSpace(node.ErrorMessage))
        {
            lines.Add(node.ErrorMessage);
        }

        if (!string.IsNullOrWhiteSpace(node.ErrorStackTrace))
        {
            lines.Add(node.ErrorStackTrace);
        }

        return string.Join(Environment.NewLine, lines);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            lock (_serverLock)
            {
                foreach (var server in _assemblyServers.Values)
                {
                    server.Dispose();
                }
                _assemblyServers.Clear();
            }

            // Clean up temp files
            try
            {
                if (File.Exists(_mutantFilePath))
                {
                    File.Delete(_mutantFilePath);
                }
                // Only has anything to do when the runner is disposed while still in per-test mode,
                // leaving the mode deletes these files and forgets the assemblies they belong to
                DeletePerTestFiles();
            }
            catch (Exception ex)
            {
                // Ignore cleanup errors
                _logger.LogWarning(ex, "{RunnerId}: Failed to clean up temp files", RunnerId);
            }
            DeleteCoverageFiles();
        }
        _disposed = true;
    }
}
