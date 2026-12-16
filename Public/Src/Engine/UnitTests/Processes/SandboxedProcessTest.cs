// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using BuildXL.Native.IO.Windows;
using BuildXL.Pips;
using BuildXL.Processes;
using BuildXL.Processes.Internal;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Core.Tasks;
using BuildXL.Utilities.Instrumentation.Common;
using Microsoft.Win32.SafeHandles;
using Test.BuildXL.Executables.TestProcess;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;
using static BuildXL.Utilities.Core.FormattableStringEx;
using FileUtilities = BuildXL.Native.IO.FileUtilities;
using ProcessDumperEvent = BuildXL.Processes.Tracing.LogEventId;
using ProcessResourceUsage = BuildXL.Interop.Unix.Process.ProcessResourceUsage;
using ProcessResourceUsageSample = BuildXL.Interop.Unix.Process.ProcessResourceUsageSample;
#pragma warning disable AsyncFixer02

namespace Test.BuildXL.Processes
{
    public sealed class SandboxedProcessTest : SandboxedProcessTestBase
    {
        private const uint HandleFlagInherit = 1;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetHandleInformation(SafeFileHandle handle, out uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekNamedPipe(SafeHandle handle, byte[] buffer, int bufferSize, out int bytesRead, out int bytesAvailable, IntPtr bytesLeftThisMessage);

        private ITestOutputHelper TestOutput { get; }

        public SandboxedProcessTest(ITestOutputHelper output)
            : base(output)
        {
            TestOutput = output;
            RegisterEventSource(global::BuildXL.Processes.ETWLogger.Log);
        }

        private sealed class MyListener : IDetoursEventListener
        {
            private readonly ISet<string> m_fileAccesses = new HashSet<string>();

            public IEnumerable<string> FileAccesses => m_fileAccesses;
            public int FileAccessPathCount => m_fileAccesses.Count;
            public int ProcessMessageCount { get; private set; }
            public int DebugMessageCount { get; private set; }
            public int ProcessDataMessageCount { get; private set; }
            public int ProcessDetouringStatusMessageCount { get; private set; }

            private readonly List<string> m_debugMessages = new ();

            public IEnumerable<string> DebugMessages => m_debugMessages;

            public override void HandleDebugMessage(DebugData debugData)
            {
                DebugMessageCount++;
                m_debugMessages.Add(debugData.DebugMessage);
            }

            public override void HandleFileAccess(FileAccessData fileAccessData)
            {
                if (fileAccessData.Operation == ReportedFileOperation.Process)
                {
                    ProcessMessageCount++;
                }

                m_fileAccesses.Add(fileAccessData.Path);
            }

            public override void HandleProcessData(ProcessData processData)
            {
                ProcessDataMessageCount++;
            }

            public override void HandleProcessDetouringStatus(ProcessDetouringStatusData processDetouringStatusData)
            {
                ProcessDetouringStatusMessageCount++;
            }
        }

        private SandboxedProcessInfo GetEchoProcessInfo(string message, IDetoursEventListener detoursListener = null, bool useStdErr = false)
            => ToProcessInfo(EchoProcess(message, useStdErr), detoursListener: detoursListener);

        private SandboxedProcessInfo GetInfiniteWaitProcessInfo()
            => ToProcessInfo(ToProcess(Operation.Block()));

        private async Task CheckEchoProcessResult(SandboxedProcessResult result, string echoMessage)
        {
            var stdout = await result.StandardOutput.ReadValueAsync();
            var stderr = await result.StandardError.ReadValueAsync();
            if (result.Killed)
            {
                string survivingProcesses = result.SurvivingChildProcesses != null ? string.Join(",", result.SurvivingChildProcesses.Select(reportedProcess => reportedProcess.Path)) : "none";
                XAssert.Fail($"Process claims it or a child process was killed; exit code: {result.ExitCode}, stdout: '{stdout.Trim()}', " +
                    $"stderr: '{stderr.Trim()}'. Diagnostic information:{Environment.NewLine}{result.DiagnosticMessage}{Environment.NewLine}SurvivingChidren:{survivingProcesses}");
            }

            XAssert.AreEqual(0, result.ExitCode, "Unexpected error code; stdout: '{0}', stderr: '{1}'", stdout, stderr);
            XAssert.AreEqual(string.Empty, stderr.Trim());
            XAssert.AreEqual(echoMessage, stdout.Trim());
        }

        [Fact]
        public void WinDetours2RequiresWindows()
        {
            var info = GetEchoProcessInfo("not started");
            info.SandboxKind = SandboxKind.None;
            using (ISandboxedProcess process = SandboxedProcessFactory.Create(info, forceSandboxing: false, isWindowsOS: false))
            {
                Assert.IsType<UnsandboxedProcess>(process);
            }

            info.SandboxKind = SandboxKind.WinDetours2;
            var exception = Assert.Throws<PlatformNotSupportedException>(() =>
            {
                using ISandboxedProcess process = SandboxedProcessFactory.Create(info, forceSandboxing: false, isWindowsOS: false);
            });
            Assert.Contains(nameof(SandboxKind.WinDetours2), exception.Message);
            Assert.Contains("Windows", exception.Message);
            Assert.Equal(SandboxKind.WinDetours2, info.SandboxKind);
        }

        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SandboxRootDoesNotInheritUnrelatedHandle(bool hookOutputs)
        {
            using NamedPipeServerStream pipe = Pipes.CreateNamedPipeServerStream(
                PipeDirection.In,
                PipeOptions.Asynchronous,
                PipeOptions.None,
                out SafeFileHandle writer,
                markClientHandleInheritable: true);
            using (writer)
            {
                if (!GetHandleInformation(writer, out uint flags))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetHandleInformation");
                }

                XAssert.IsTrue((flags & HandleFlagInherit) != 0, "The unrelated host pipe writer must be inheritable.");

                string marker = Guid.NewGuid().ToString("N");
                var outputFile = CreateOutputFileArtifact();
                var operations = new List<Operation>
                {
                    Operation.WriteToInheritedHandle(writer.DangerousGetHandle(), marker),
                    Operation.WriteFile(outputFile, "reported"),
                };

                if (hookOutputs)
                {
                    operations.Add(Operation.Echo("standard output"));
                    operations.Add(Operation.Echo("standard error", useStdErr: true));
                }

                var process = ToProcess(operations.ToArray());
                var info = new SandboxedProcessInfo(
                    Context.PathTable,
                    fileStorage: null,
                    fileName: process.Executable.Path.ToString(Context.PathTable),
                    disableConHostSharing: false,
                    loggingContext: LoggingContext)
                {
                    Arguments = process.Arguments.ToString(Context.PathTable),
                    WorkingDirectory = TemporaryDirectory,
                    PipSemiStableHash = 0x1234,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                };
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;
                info.FileAccessManifest.ReportFileAccesses = true;

                var stdout = new List<string>();
                var stderr = new List<string>();
                if (hookOutputs)
                {
                    info.StandardOutputObserver = stdout.Add;
                    info.StandardErrorObserver = stderr.Add;
                }

                SandboxedProcessResult result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.IsFalse(result.Killed);
                XAssert.IsNotNull(result.FileAccesses);
                XAssert.IsTrue(result.FileAccesses.Any(access => access.Operation == ReportedFileOperation.Process));
                string outputPath = outputFile.Path.ToString(Context.PathTable);
                XAssert.IsTrue(result.FileAccesses.Any(access => access.GetPath(Context.PathTable) == outputPath));
                XAssert.AreEqual("reported", File.ReadAllText(outputPath));

                if (hookOutputs)
                {
                    XAssert.AreEqual("standard output", string.Join("", stdout).Trim());
                    XAssert.AreEqual("standard error", string.Join("", stderr).Trim());
                }

                byte[] buffer = new byte[128];
                if (!PeekNamedPipe(pipe.SafePipeHandle, buffer, buffer.Length, out int bytesRead, out int bytesAvailable, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "PeekNamedPipe");
                }

                XAssert.AreEqual(0, bytesAvailable, $"The sandbox root wrote to an unrelated inherited host pipe: {Encoding.UTF8.GetString(buffer, 0, bytesRead)}");
            }
        }

        [FactIfSupported(requiresUnixBasedOperatingSystem: true)]
        public async Task UnixInheritedDescriptorWritesToStandardOutput()
        {
            string marker = Guid.NewGuid().ToString("N");
            var info = ToProcessInfo(ToProcess(
                Operation.WriteToInheritedHandle(new IntPtr(-1), "excluded"),
                Operation.WriteToInheritedHandle(new IntPtr(1), marker)));

            SandboxedProcessResult result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
            XAssert.AreEqual(marker, (await result.StandardOutput.ReadValueAsync()).Trim());
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)] // reported files are not consistent on Mac
        public async Task CheckDetoursNotifications()
        {
            async Task<SandboxedProcessResult> RunEchoProcess(IDetoursEventListener detoursListener = null)
            {
                var echoMessage = "Success";
                var info = GetEchoProcessInfo(echoMessage, detoursListener);

                info.FileAccessManifest.LogProcessData = true;
                info.FileAccessManifest.LogProcessDetouringStatus = true;
                info.FileAccessManifest.ReportFileAccesses = true;
                info.FileAccessManifest.ReportProcessArgs = true;
                info.DiagnosticsEnabled = true;

                var result = await RunProcess(info);
                await CheckEchoProcessResult(result, echoMessage);
                return result;
            }

            IEnumerable<string> CleanFileAccesses(IEnumerable<string> fileAccesses)
            {
                if (!OperatingSystemHelper.IsUnixOS)
                {
                    var inetCache = SpecialFolderUtilities.GetFolderPath(Environment.SpecialFolder.InternetCache);
                    fileAccesses = fileAccesses.Where(a => !a.StartsWith(inetCache, OperatingSystemHelper.PathComparison));
                }

                return fileAccesses.Select(a => a.ToCanonicalizedPath()).Distinct();
            }

            int ComputeNumAccessedPaths(SandboxedProcessResult result)
            {
                return CleanFileAccesses(result.FileAccesses.Select(a => a.GetPath(Context.PathTable))).Count();
            }

            int numFilePathAccesses = 0;
            int numProcesses = 0;
            int numProcessDetoursStatuses = 0;

            // 1st run: no listener --> just record counts
            {
                var result = await RunEchoProcess();
                numFilePathAccesses = ComputeNumAccessedPaths(result);
                numProcesses = result.Processes.Count();
                numProcessDetoursStatuses = result.DetouringStatuses.Count();
            }

            // 2nd run: empty listener --> assert that the listener counts are 0s, and counts from 'result' didn't change
            {
                var myListener = new MyListener();
                var result = await RunEchoProcess(myListener);

                // check the listener didn't receive any messages
                XAssert.AreEqual(0, myListener.DebugMessageCount);
                XAssert.AreEqual(0, myListener.FileAccessPathCount);
                XAssert.AreEqual(0, myListener.ProcessDataMessageCount);
                XAssert.AreEqual(0, myListener.ProcessDetouringStatusMessageCount);

                // check that the message counts remained the same
                XAssert.AreEqual(numFilePathAccesses, ComputeNumAccessedPaths(result));
                XAssert.AreEqual(numProcesses, result.Processes.Count());
                XAssert.AreEqual(numProcessDetoursStatuses, result.DetouringStatuses.Count());
            }

            // 3rd run: with non-empty listener --> assert that the listener counts are the same as previously recorded ones
            {
                var myListener = new MyListener();
                myListener.SetMessageHandlingFlags(
                    MessageHandlingFlags.DebugMessageNotify |
                    MessageHandlingFlags.FileAccessNotify |
                    MessageHandlingFlags.ProcessDataNotify |
                    MessageHandlingFlags.ProcessDetoursStatusNotify);

                var result = await RunEchoProcess(myListener);
                
                XAssert.AreEqual(0, myListener.DebugMessageCount, string.Join(Environment.NewLine, myListener.DebugMessages));
                XAssert.AreEqual(numFilePathAccesses, CleanFileAccesses(myListener.FileAccesses).Count());
                XAssert.AreEqual(numProcesses, myListener.ProcessMessageCount);
                XAssert.AreEqual(numProcessDetoursStatuses, myListener.ProcessDetouringStatusMessageCount);
            }
        }

        public static IEnumerable<object[]> CmdExeLocationsData()
        {
            yield return new object[] { CmdHelper.CmdX64 };
            yield return new object[] { CmdHelper.CmdX86 };
        }

        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [MemberData(nameof(CmdExeLocationsData))]
        public async Task Start(string cmdExeLocation)
        {
            var echoMessage = "Success";
            using (var tempFiles = new TempFileStorage(canGetFileNames: false))
            {
                var pt = new PathTable();
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, cmdExeLocation, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = "/d /c echo " + echoMessage,
                        WorkingDirectory = string.Empty,
                        DiagnosticsEnabled = true,
                    };

                var result = await RunProcess(info);
                await CheckEchoProcessResult(result, echoMessage);
            }
        }

        [Fact]
        public async Task StartKill()
        {
            var info = GetInfiniteWaitProcessInfo();
            using (ISandboxedProcess process = await StartProcessAsync(info))
            {
                // process is running in an infinite loop, let's kill it
                TestOutput.WriteLine($"Starting ISandboxedProcess.KillAsync({process.ProcessId})");
                try
                {
                    if (OperatingSystemHelper.IsLinuxOS)
                    {
                        await process.KillAsync().WithTimeoutAsync(TimeSpan.FromSeconds(60)); // This should never take 60 seconds
                    }
                    else
                    {
                        await process.KillAsync();
                    }
                }
                catch(TimeoutException e)
                {
                    XAssert.IsTrue(false, $"KillAsync timed out after running for 60 seconds. Exception: {e}");
                }
                TestOutput.WriteLine("Finished ISandboxedProcess.KillAsync()");
                
                TestOutput.WriteLine("Starting ISandboxedProcess.GetResultAsync()");
                SandboxedProcessResult result = null;
                try
                {
                    if (OperatingSystemHelper.IsLinuxOS)
                    {
                        result = await process.GetResultAsync().WithTimeoutAsync(TimeSpan.FromSeconds(60)); // This should never take 60 seconds
                    }
                    else
                    {
                        result = await process.GetResultAsync();
                    }
                }
                catch (TimeoutException e)
                {
                    XAssert.IsTrue(false, $"GetResultAsync timed out after running for 60 seconds. Exception: {e}");
                }
                TestOutput.WriteLine("Finished ISandboxedProcess.GetResultAsync()");

                XAssert.IsTrue(result.Killed);
                XAssert.IsFalse(result.TimedOut, "Process claims it was timed out, but instead it was killed.");
            }
        }

        [Fact]
        public async Task StartTimeout()
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            var info = GetInfiniteWaitProcessInfo();
            info.Timeout = new TimeSpan(1); // 1 tick == 100 nanoseconds

            // process is running in an infinite loop, but we have a timeout installed
            SandboxedProcessResult result = await RunProcess(info);
            XAssert.IsTrue(result.TimedOut);
            XAssert.IsTrue(result.Killed);
            XAssert.AreEqual(ExitCodes.Timeout, result.ExitCode);
            // This event is logged when a timed out process is dumped sucessfully.
            AssertVerboseEventLogged(ProcessDumperEvent.DumpSurvivingPipProcessChildrenStatus, 1);
        }

        [Fact]
        public async Task SuspensionExtendsTimeout()
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            var info = GetInfiniteWaitProcessInfo();

            using (ISandboxedProcess process = await TryStartProcessAndSuspendImmediately(info, 100, multiplier: 2, retries: 5))
            {
                // If this fails a lot, consider changing the knobs above
                XAssert.IsNotNull(process, "Unable to start sandboxed process and suspend it immediately");

                // The process will time out next, but we will grant it more time while suspended
                await Task.Delay((int)(info.Timeout.Value.TotalMilliseconds * 4));

                // Kill it while suspended
                await process.KillAsync();

                SandboxedProcessResult result = await process.GetResultAsync();
                XAssert.IsTrue(result.Killed);
                XAssert.IsFalse(result.TimedOut, "Process claims it was timed out, but instead it was killed.");
            }
        }

        [Fact]
        public async Task SuspendResumeTimeout()
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            var info = GetInfiniteWaitProcessInfo();

            using (ISandboxedProcess process = await TryStartProcessAndSuspendImmediately(info, 100, multiplier: 2, retries: 5))
            {
                // If this fails a lot, consider changing the knobs above
                XAssert.IsNotNull(process, "Unable to start sandboxed process and suspend it immediately");

                // The process will definitely time out next, but we will grant it more time
                await Task.Delay((int)(info.Timeout.Value.TotalMilliseconds * 4));

                // This will succeed because the timeout was extended
                var resumeSucceeded = process.TryResumeProcess();
                XAssert.IsTrue(resumeSucceeded);

                // Now we will definitely time out
                var result = await process.GetResultAsync();
                XAssert.IsTrue(result.TimedOut);
            }
        }

        private async Task<ISandboxedProcess> TryStartProcessAndSuspendImmediately(SandboxedProcessInfo info, double timeout, double multiplier = 2, int retries = 5)
        {
            // When starting the process with a timeout, there's a chance that we won't be able to suspend it before
            // the time is consumed and the process is killed. We try to do it a few times and return the "suspended"
            // process, or null if we failed every time.
            for (var i = 0; i < retries; i++)
            {
                info.Timeout = TimeSpan.FromMilliseconds(timeout);
                var process = await StartProcessAsync(info);
                var suspendedResult = process.TryEmptyWorkingSet(isSuspend: true);
                if (suspendedResult == EmptyWorkingSetResult.Success)
                {
                    return process;
                }

                // We failed, try again
                process.Dispose();
                timeout *= multiplier;
            }

            return null;
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task JobCounters()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string tempFileName = tempFiles.GetUniqueFileName();

                var pt = new PathTable();
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, CmdHelper.CmdX86, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = "/d /c sleep 1s > " + CommandLineEscaping.EscapeAsCommandLineWord(tempFileName),
                    };

                info.FileAccessManifest.FailUnexpectedFileAccesses = false;

                SandboxedProcessResult result = await RunProcess(info);
                XAssert.IsFalse(result.Killed, "Process claims it or a child process was killed.");
                XAssert.AreEqual(1, result.ExitCode);
                XAssert.IsTrue(
                    result.JobAccountingInformation.HasValue,
                    "Job accounting info expected when the OS supports nested jobs");

                JobObject.AccountingInformation accounting = result.JobAccountingInformation.Value;

                if (result.PrimaryProcessTimes.TotalProcessorTime != TimeSpan.Zero)
                {
                    XAssert.AreNotEqual(
                        TimeSpan.Zero,
                        accounting.UserTime + accounting.KernelTime,
                        "Expected a non-zero user+kernel time.");
                }

                XAssert.AreNotEqual(0UL, accounting.MemoryCounters.PeakWorkingSet, "Expecting non-zero memory usage");
                XAssert.AreEqual(0UL, accounting.MemoryCounters.AverageWorkingSet, "Expecting zero memory usage");

                // AverageCommitSize can be 0, so it's not verified to be non-zero.

                // Prior to Win10, cmd.exe launched within a job but its associated conhost.exe was exempt from the job.
                // That changed with Bug #633552
                // Unfortunately, the unit test runner isn't manifested to support Win10, so we can't easily check the
                // version.
                XAssert.IsTrue(
                    accounting.NumberOfProcesses == 1 || accounting.NumberOfProcesses == 2,
                    "Expected one main process and no child processes (prior to Win10), or one child conhost.exe on Win10");

                XAssert.AreNotEqual(
                    accounting.IO.WriteCounters.TransferCount >= 3,
                    "Expected at least three bytes written (echo XXX > file)");
            }
        }

        /// <summary>
        /// Checks if process A and B are dumped successfully.
        /// </summary>
        ///                Root
        ///                 |
        ///              -------
        ///                |   |     
        ///                A   B
        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task SurvivorsShouldBeDumped()
        {
            var testProcessName = Path.GetFileNameWithoutExtension(TestProcessExecutable.Path.ToString(Context.PathTable));

            string pidDirectory = Path.Combine(TemporaryDirectory, "pids");
            Directory.CreateDirectory(pidDirectory);

            string childAPidFile = Path.Combine(pidDirectory, "childA");
            string childBPidFile = Path.Combine(pidDirectory, "childB");

            string dumpDirectory = Path.Combine(TemporaryDirectory, "dumps");
            Directory.CreateDirectory(dumpDirectory);

            // Two process A and B are created.
            var info = ToProcessInfo(ToProcess(
                Operation.SpawnAndWritePidFile(
                    Context.PathTable,
                    waitToFinish: false,
                    pidFile: FileArtifact.CreateOutputFile(AbsolutePath.Create(Context.PathTable, childAPidFile)),
                    doNotInfer: false,
                    executable: null,
                    Operation.Block()),
                Operation.SpawnAndWritePidFile(
                    Context.PathTable,
                    waitToFinish: false,
                    pidFile: FileArtifact.CreateOutputFile(AbsolutePath.Create(Context.PathTable, childBPidFile)),
                    doNotInfer: false,
                    executable: null,
                    Operation.Block())));
            info.SurvivingPipProcessChildrenDumpDirectory = dumpDirectory;

            var result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsNotNull(result.SurvivingChildProcesses);

            XAssert.IsTrue(File.Exists(childAPidFile));
            XAssert.IsTrue(File.Exists(childBPidFile));

            int childAPid = int.Parse(File.ReadAllText(childAPidFile));
            int childBPid = int.Parse(File.ReadAllText(childBPidFile));

            var zippedDumpFiles = Directory.EnumerateFiles(dumpDirectory, "*.zip");
            // Process A and B are dumped successfully hence two dump files are created.
            // These files follow the pattern-> immediateParentProcessId-processId-processName.
            XAssert.IsTrue(
                zippedDumpFiles.Any(z => z.EndsWith($"_{childAPid}_{testProcessName}.zip")),
                $"Looking for a file with prefix: _{childAPid}_{testProcessName}.zip, but found files: {string.Join("; ", zippedDumpFiles)}");
            XAssert.IsTrue(
                zippedDumpFiles.Any(z => z.EndsWith($"_{childBPid}_{testProcessName}.zip")),
                $"Looking for a file with prefix: _{childBPid}_{testProcessName}.zip, but found files: {string.Join("; ", zippedDumpFiles)}");
        }

        /// <summary>
        /// Checks if dumping occurs successfully when A exists before C completes.
        /// </summary>
        ///                Root
        ///                 |
        ///              -------
        ///                |        
        ///                A   
        ///                |
        ///              -----
        ///                |            
        ///                C 
        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task DumpSurvivngOrphanChildProcess()
        {
            var testProcessName = Path.GetFileNameWithoutExtension(TestProcessExecutable.Path.ToString(Context.PathTable));

            string pidDirectory = Path.Combine(TemporaryDirectory, "pids");
            Directory.CreateDirectory(pidDirectory);

            string childAPidFile = Path.Combine(pidDirectory, "childA");
            string childCPidFile = Path.Combine(pidDirectory, "childC");

            string dumpDirectory = Path.Combine(TemporaryDirectory, "dumps");
            Directory.CreateDirectory(dumpDirectory);

            // Create process A, C.
            var info = ToProcessInfo(ToProcess(
                Operation.SpawnAndWritePidFile(
                    Context.PathTable,
                    waitToFinish: false,
                    pidFile: FileArtifact.CreateOutputFile(AbsolutePath.Create(Context.PathTable, childAPidFile)),
                    doNotInfer: false,
                    executable: null,
                    Operation.SpawnAndWritePidFile(Context.PathTable, waitToFinish: false, pidFile: FileArtifact.CreateOutputFile(AbsolutePath.Create(Context.PathTable, childCPidFile)), doNotInfer: false, executable: null, Operation.Block()) 
                    )));

            info.SurvivingPipProcessChildrenDumpDirectory = dumpDirectory;

            var result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode);
            // SurvivingChildren should not be null as process C was dumped successfully.
            XAssert.IsNotNull(result.SurvivingChildProcesses);
            XAssert.IsTrue(File.Exists(childCPidFile));
            XAssert.IsTrue(File.Exists(childAPidFile));

            // Obtain process ids.
            int childCPid = int.Parse(File.ReadAllText(childCPidFile));
            int childAPid = int.Parse(File.ReadAllText(childAPidFile));

            var zippedDumpFiles = Directory.EnumerateFiles(dumpDirectory, "*.zip");
            // If we are able to dump a process successfully, dump file should exists.
            // Every dump file should have the following file name structure-> - immediatedParentProcessId-childProcessId-processName.
            // If the immediate parent process has exited then the parentProcessId is 0.
            XAssert.IsTrue(
                zippedDumpFiles.Any(z => z.EndsWith($"_{childAPid}_{childCPid}_{testProcessName}.zip")),
               $"Looking for a file with prefix: _{childAPid}_{childCPid}_{testProcessName}.zip, but found files: {string.Join("; ", zippedDumpFiles)}");
            // Process A is not dumped since it has exited.
            XAssert.IsFalse(zippedDumpFiles.Any(z => z.EndsWith($"_{childAPid}_{testProcessName}.zip")));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Survivors(bool includeAllowedSurvivingChildren)
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            var testProcessName = TestProcessExecutable.Path.GetName(Context.PathTable).ToString(Context.PathTable.StringTable);

            var info = ToProcessInfo(ToProcess(
                Operation.Spawn(Context.PathTable, waitToFinish: true, Operation.Echo("hi")),
                Operation.Spawn(Context.PathTable, waitToFinish: false, Operation.Block())));

            // We'll wait for at most 1 seconds for nested processes to terminate, as we know we'll have to wait by design of the test
            // We'll wait longer to test allowed surviving children.
            info.NestedProcessTerminationTimeout = includeAllowedSurvivingChildren ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(1);

            if (includeAllowedSurvivingChildren)
            {
                info.AllowedSurvivingChildProcessNames = new[]
                {
                    testProcessName,
                    Path.GetFileName(CmdHelper.Conhost)
                };
            }

            // Use wall-clock time.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var counters = SandboxedProcessFactory.Counters;
            var statisticsBefore = counters.AsStatistics("SandboxedProcess");
            var eofWaitTimeBefore = counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ReportEofWaitDuration);

            var result = await RunProcess(info);

            sw.Stop();

            XAssert.IsTrue(counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ReportEofWaitDuration) > eofWaitTimeBefore);
            if (!includeAllowedSurvivingChildren)
            {
                var statisticsAfter = counters.AsStatistics("SandboxedProcess");
                XAssert.IsTrue(
                    statisticsAfter["SandboxedProcess.ChildProcessWaitDurationMs"] > statisticsBefore["SandboxedProcess.ChildProcessWaitDurationMs"],
                    "The blocked child must contribute time to the job completion wait statistic.");
            }

            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsNotNull(result.SurvivingChildProcesses);

            ToFileNames(result.SurvivingChildProcesses, out var survivorProcessNames, out var survivorNamesJoined);
            ToFileNames(result.Processes, out var reportedProcessNames, out var reportedNamesJoined);

            if (includeAllowedSurvivingChildren)
            {
                // Note that one of the spawned process is blocked indefinitely.
                // However, when surviving children are included, then that process should be killed right-away without waiting.
                if (sw.ElapsedMilliseconds >= info.NestedProcessTerminationTimeout.TotalMilliseconds)
                {
                    // If process is not killed, then there are surviving children that are not allowed.
                    XAssert.IsTrue(
                        survivorProcessNames.IsProperSupersetOf(info.AllowedSurvivingChildProcessNames),
                        "Survivors: {0}, Allowed survivors: {1}",
                        survivorNamesJoined,
                        string.Join(" ; ", info.AllowedSurvivingChildProcessNames));
                }
            }

            // TestProcess must have survived
            XAssert.Contains(survivorProcessNames, testProcessName);

            // conhost.exe may also have been alive. Win10 changed conhost to longer be excluded from job objects.
            var conhostName = Path.GetFileName(CmdHelper.Conhost);
            if (survivorProcessNames.Contains(conhostName))
            {
                // With new Win10, there can be multiple surviving conhost.
                XAssert.IsTrue(
                    result.SurvivingChildProcesses.Count() >= 2,
                    "Unexpected survivors (cmd and conhost were present, but extras were as well): {0}",
                    survivorNamesJoined);                
            }
            else
            {
                XAssert.AreEqual(
                    1,
                    result.SurvivingChildProcesses.Count(),
                    "Unexpected survivors: {0}",
                    string.Join(", ", survivorProcessNames.Except(new[] { testProcessName })));
            }

            // We ignore the Conhost process when checking if all survivors got reported, as Conhost seems very special
            foreach (var survivor in survivorProcessNames.Except(new[] { conhostName }))
            {
                XAssert.Contains(reportedProcessNames, survivor);
            }

            void ToFileNames(IEnumerable<ReportedProcess> processes, out HashSet<string> set, out string joined)
            {
                set = new HashSet<string>(processes.Select(p => p.Path).Select(Path.GetFileName), OperatingSystemHelper.PathComparer);
                joined = string.Join(" ; ", set);
            }
        }

        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)] // same as Survivors, but using cmd.exe
        [MemberData(nameof(CmdExeLocationsData))]
        public async Task SurvivorsHaveCommandLines(string cmdExeLocation)
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            using (var tempFiles = new TempFileStorage(canGetFileNames: false))
            {
                var pt = new PathTable();
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, cmdExeLocation, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = "/d /c start /B FOR /L %i IN (0,0,1) DO @rem",

                        // launches another cmd.exe that runs how you do an infinite loop with cmd.exe
                        // we'll wait for at most 1 seconds for nested processes to terminate, as we know we'll have to wait by design of the test
                        NestedProcessTerminationTimeout = TimeSpan.FromSeconds(1)
                    };
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;
                var result = await RunProcess(info);

                // after we detect surviving child processes, we kill them, so this test won't leave around zombie cmd.exe processes
                XAssert.IsNotNull(result.SurvivingChildProcesses);
                XAssert.AreNotEqual(0, result.SurvivingChildProcesses.Count());

                foreach (var survivorProcess in result.SurvivingChildProcesses)
                {
                    XAssert.IsTrue(!string.IsNullOrEmpty(survivorProcess.ProcessArgs), "Reported process did not have a command line: {0}", survivorProcess.Path);
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task QuickSurvivors(bool waitToFinish)
        {
            if (!OperatingSystemHelper.IsWindowsOS)
            {
                return;
            }

            const string echoMessage = "Hello from a child process";
            var spawnOperation = Operation.Spawn(Context.PathTable, waitToFinish, Operation.Echo(echoMessage));
            var info = ToProcessInfo(ToProcess(spawnOperation));
            info.DiagnosticsEnabled = true;
            var counters = SandboxedProcessFactory.Counters;
            var childWaitTimeBefore = counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ChildProcessWaitDuration);
            var eofWaitTimeBefore = counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ReportEofWaitDuration);

            var result = await RunProcess(info);

            XAssert.IsTrue(counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ChildProcessWaitDuration) > childWaitTimeBefore);
            XAssert.IsTrue(counters.GetElapsedTime(SandboxedProcessFactory.SandboxedProcessCounters.ReportEofWaitDuration) > eofWaitTimeBefore);

            // no survivors
            XAssert.IsNull(result.SurvivingChildProcesses);

            // at least two reported processes (conhost may be there as well on Windows)
            XAssert.IsNotNull(result.Processes);
            XAssert.IsTrue(result.Processes.Count >= 2, "Expected to see at least 2 processes, got {0}", result.Processes.Count);

            // only if waitToFinish is true the console output will contain the echoed message from the child process
            if (waitToFinish)
            {
                await CheckEchoProcessResult(result, echoMessage);
            }
        }

        [Fact]
        public async Task AccessesFromOrphanProcessesAreCaptured()
        {
            var outFile = CreateOutputFileArtifact(prefix: "orphan");
            // Spawn a process that waits for 500ms and writes to a file. The root process does not wait for it, making it an orphan process.
            var spawnOperation = Operation.Spawn(Context.PathTable, waitToFinish: false, Operation.Sleep(500), Operation.WriteFile(outFile, "orphan content"));
            var info = ToProcessInfo(ToProcess(spawnOperation));
            // Give the nested process enought time to finish writing to the file.
            info.NestedProcessTerminationTimeout = TimeSpan.FromSeconds(10);
            info.DiagnosticsEnabled = true;

            var result = await RunProcess(info);
            // The file written by the orphan process is statically declared, so BuildXL will enforce the file is written
            XAssert.AreEqual(0, result.ExitCode);
            // no survivors
            XAssert.IsNull(result.SurvivingChildProcesses);
        }

        [Fact]
        public async Task StandardError()
        {
            const string errorMessage = "Error";
            var info = GetEchoProcessInfo(errorMessage, useStdErr: true);
            SandboxedProcessResult result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
            XAssert.AreEqual("Error", (await result.StandardError.ReadValueAsync()).Trim());
        }

        [Fact]
        public async Task StandardOutputToFile()
        {
            const string Expected = "Success";
            var info = GetEchoProcessInfo(Expected);
            var result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
            await result.StandardOutput.SaveAsync();
            XAssert.AreEqual(Expected, File.ReadAllText(result.StandardOutput.FileName).Trim());
            XAssert.AreEqual(Expected, (await result.StandardOutput.ReadValueAsync()).Trim());
        }

        [Fact]
        public async Task NoStandardInputTerminates()
        {
            // Regression test for Bug 51148: BuildXL used to stop responding if process requires console input, but none was supplied.
            var info = ToProcessInfo(ToProcess(Operation.ReadStdIn()));
            var result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
        }

        // The following test tests only that enabling and disabling the ConHost sharing is not crashing.
        // There is no validation of process hierarchy.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task UseDisabledAndEnabledConHostSharing(bool disableConHostSharing)
        {
            var echoMessage = "hi";
            var info = ToProcessInfo(EchoProcess(echoMessage), disableConHostSharing: disableConHostSharing);
            info.DiagnosticsEnabled = true;
            SandboxedProcessResult result = await RunProcess(info);
            await CheckEchoProcessResult(result, echoMessage);
        }

        [Fact]
        public async Task StandardInput()
        {
            string[] inputLines = new[] { "0", "2", "42", "1" };
            string input = string.Join(Environment.NewLine, inputLines);
            using (var reader = new StringReader(input))
            {
                var info = ToProcessInfo(ToProcess(Operation.ReadStdIn()));
                info.StandardInputReader = reader;
                var result = await RunProcess(info);

                XAssert.AreEqual(0, result.ExitCode);
                string stdout = await result.StandardOutput.ReadValueAsync();
                XAssert.ArrayEqual(inputLines, ToLines(stdout.Trim(new char[] { '\uFEFF', '\u200B' })));
            }
        }

        [Fact]
        public async Task UnicodeArguments()
        {
            var outFile = CreateOutputFileArtifact(prefix: "\u2605");
            var content = "∂ßœ∑∫µπø";
            var info = ToProcessInfo(ToProcess(Operation.WriteFile(outFile, content)));
            var result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode);
            var outFilePath = outFile.Path.ToString(Context.PathTable);
            XAssert.AreEqual(content, File.ReadAllText(outFilePath).Trim());
        }

        [Fact]
        public async Task LargeStandardOutputToFile()
        {
            var s = new string('S', 100);
            var info = ToProcessInfo(ToProcess(
                Operation.Echo(s),
                Operation.Echo(s)));
            info.MaxLengthInMemory = s.Length - 1;
            info.DiagnosticsEnabled = true;
            var result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsFalse(result.Killed, $"Process claims that it was killed. Diagnostic information: \n {result.DiagnosticMessage}");
            XAssert.IsFalse(result.StandardOutput.HasException);
            XAssert.IsTrue(result.StandardOutput.HasLength);
            XAssert.AreEqual(result.StandardOutput.Length, (s.Length + Environment.NewLine.Length) * 2);

            await result.StandardOutput.SaveAsync();
            var expectedLines = new[] { s, s };

            string fileName = result.StandardOutput.FileName;
            XAssert.ArrayEqual(expectedLines, File.ReadAllLines(fileName));
            string stdout = await result.StandardOutput.ReadValueAsync();
            XAssert.AreEqual(expectedLines, ToLines(stdout));
        }

        [Fact]
        public async Task ExitCode()
        {
            var exitCode = 42;
            var info = ToProcessInfo(ToProcess(Operation.Fail(exitCode)));
            var result = await RunProcess(info);
            XAssert.AreEqual(exitCode, result.ExitCode);
        }

        [Fact]
        public async Task EnvironmentVariables()
        {
            var envVarName = "ENV" + Guid.NewGuid().ToString().Replace("-", string.Empty);
            var envVarValue = "Success";
            var info = ToProcessInfo(
                ToProcess(Operation.ReadEnvVar(envVarName)),
                overrideEnvVars: new Dictionary<string, string>
                {
                    [envVarName] = envVarValue
                });

            info.DiagnosticsEnabled = true;
            SandboxedProcessResult result = await RunProcess(info);
            await CheckEchoProcessResult(result, echoMessage: envVarValue);
        }

        [Fact]
        public async Task WorkingDirectory()
        {
            var workingDir = CreateUniqueDirectory(prefix: "pwd-test").ToString(Context.PathTable);
            var info = ToProcessInfo(ToProcess(Operation.EchoCurrentDirectory()));
            info.WorkingDirectory = workingDir;

            var result = await RunProcess(info);
            var stdout = await result.StandardOutput.ReadValueAsync();
            XAssert.AreEqual(0, result.ExitCode);
            XAssert.AreEqual(workingDir, stdout.Trim());
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ProcessId()
        {
            var wmic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wbem", "wmic.exe");
            var find = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "find.exe");

            if (!File.Exists(wmic) || !File.Exists(find))
            {
                // Microsoft DevBox may not have WMIC.exe installed.
                return;
            }

            using (var tempFiles = new TempFileStorage(canGetFileNames: false))
            {
                var pt = new PathTable();
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, CmdHelper.CmdX64, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = $"/d /c {wmic} process get parentprocessid,name|{find} \"WMIC\"",
                    };
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;
                using (ISandboxedProcess process = await StartProcessAsync(info))
                {
                    SandboxedProcessResult result = await process.GetResultAsync();
                    string output = (await result.StandardOutput.ReadValueAsync()).Trim();

                    // there can be multiple instance of WMIC running concurrently,
                    // so we can only check that one of them has this process as the parent
                    var possibleProcessIds = new List<int>();
                    foreach (string s in output.Split('\n').Select(s => s.Trim()).Where(s => !string.IsNullOrEmpty(s)))
                    {
                        string t = s.StartsWith("WMIC.exe", StringComparison.Ordinal) ? s.Substring("WMIC.exe".Length).Trim() : s;

                        int i;
                        if (int.TryParse(t, out i))
                        {
                            possibleProcessIds.Add(i);
                        }
                        else
                        {
                            XAssert.Fail("Not an integer: {0}", t);
                        }
                    }

                    XAssert.IsTrue(possibleProcessIds.Contains(process.ProcessId));
                }
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ReportNoBuildExeTraceLog()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string matchingFileName = "_buildc_dep_out.pass1";
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, matchingFileName);
                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count);
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ReportNoNul()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string nulFileName = "NUL";
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, nulFileName);
                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count);
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ReportNoNulColon()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string nulFileName = "NUL:";
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, nulFileName);
                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count);
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ReportNoFolderNul()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

                string nulFileName = Path.Combine(windowsDirectory, "nul");
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, nulFileName);
                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count);
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ReportNoDriveNul()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

                string nulFileName = windowsDirectory[0] + ":nul";
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, nulFileName);
                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count);
            }
        }

        private SandboxedProcessInfo CreateCmdSandboxedProcessInfo(PathTable pt, TempFileStorage tempFiles, string fileName)
        {
            // Use unsafe probe by default because this test probes parent directories that can be directory symlinks or junctions.
            // E.g., 'd:\dbs\el\bxlint\Out' with [C:\Windows\system32\cmd.exe:52040](Probe) FindFirstFileEx(...)
            return new SandboxedProcessInfo(
                pt,
                tempFiles,
                CmdHelper.CmdX64,
                loggingContext: LoggingContext,
                disableConHostSharing: false,
                fileAccessManifest: new FileAccessManifest(pt) { ProbeDirectorySymlinkAsDirectory = true },
                sidebandWriter: null)
            {
                PipSemiStableHash = 0,
                PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                Arguments = "/d /c echo >" + CommandLineEscaping.EscapeAsCommandLineWord(fileName),
            };
        }

        private static void AddCmdDependencies(PathTable pt, SandboxedProcessInfo info)
        {
            foreach (AbsolutePath path in CmdHelper.GetCmdDependencies(pt))
            {
                info.FileAccessManifest.AddPath(path, values: FileAccessPolicy.AllowRead, mask: FileAccessPolicy.MaskNothing);
            }

            foreach (AbsolutePath path in CmdHelper.GetCmdDependencyScopes(pt))
            {
                info.FileAccessManifest.AddScope(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            }
        }

        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task ReportSingleAccess(bool expectUsn, bool reportUsn)
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var pt = new PathTable();
                string tempFileName = tempFiles.GetUniqueFileName();
                File.WriteAllText(tempFileName, "Success");
                Usn usn;
                using (FileStream fs = File.OpenRead(tempFileName))
                {
                    MiniUsnRecord? maybeUsn = FileUtilities.ReadFileUsnByHandle(fs.SafeFileHandle);
                    XAssert.IsTrue(maybeUsn.HasValue, "USN journal is either disabled or not supported by the volume");
                    usn = maybeUsn.Value.Usn;
                }

                AbsolutePath tempFilePath = AbsolutePath.Create(pt, tempFileName);
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, CmdHelper.CmdX64, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = "/d /c type " + CommandLineEscaping.EscapeAsCommandLineWord(tempFileName),
                    };
                info.FileAccessManifest.ReportFileAccesses = true; // We expect all accesses reported (we use result.FileAccesses below).
                info.FileAccessManifest.AddPath(
                    tempFilePath,
                    values: FileAccessPolicy.AllowRead | (reportUsn ? FileAccessPolicy.ReportUsnAfterOpen : 0),
                    mask: FileAccessPolicy.MaskNothing,
                    expectedUsn: expectUsn ? usn : ReportedFileAccess.NoUsn);

                // We explicitly do not set ReportAccess (testing catchall reporting)
                SandboxedProcessResult result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual("Success", (await result.StandardOutput.ReadValueAsync()).Trim());
                XAssert.AreEqual(string.Empty, (await result.StandardError.ReadValueAsync()).Trim());
                XAssert.IsNotNull(result.FileAccesses);
                ReportedProcess reportedProcess = result.FileAccesses.FirstOrDefault().Process;
                ReportedFileAccess rfa = ReportedFileAccess.Create(
                    ReportedFileOperation.CreateFile,
                    reportedProcess,
                    RequestedAccess.Read,
                    FileAccessStatus.Allowed,
                    reportUsn,

                    // Explicit flag
                    0,
                    0,
                    (reportUsn || expectUsn) ? usn : ReportedFileAccess.NoUsn,
                    DesiredAccess.GENERIC_READ,
                    ShareMode.FILE_SHARE_READ | ShareMode.FILE_SHARE_WRITE,
                    CreationDisposition.CREATE_NEW | CreationDisposition.CREATE_ALWAYS,
                    FlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
                    tempFilePath);

                AssertReportedAccessesContains(pt, result.FileAccesses, rfa);
            }
        }

        [Fact]
        public async Task ReportSingleReadAccessXPlat()
        {
            var srcFile = CreateSourceFile();

            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true; // We explicitly do not set ReportAccess (testing catchall reporting)
            fam.FailUnexpectedFileAccesses = false;
            fam.AddPath(srcFile.Path, values: FileAccessPolicy.AllowRead, mask: FileAccessPolicy.MaskNothing);

            var info = ToProcessInfo(
                ToProcess(Operation.ReadFile(srcFile)),
                fileAccessManifest: fam);

            var result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsNotNull(result.FileAccesses);

            AssertReportedAccessesContains(
                Context.PathTable,
                result.FileAccesses,
                GetFileAccessForReadFileOperation(
                    srcFile.Path,
                    result.FileAccesses.FirstOrDefault().Process,
                    denied: false,
                    explicitlyReported: false));
        }

        [Fact]
        public async Task ReportSingleUnexpectedAccess()
        {
            var srcFile = CreateSourceFile();

            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = false;
            fam.FailUnexpectedFileAccesses = false;
            fam.AddPath(srcFile.Path, values: FileAccessPolicy.Deny | FileAccessPolicy.ReportAccess, mask: FileAccessPolicy.MaskNothing);

            var info = ToProcessInfo(
                ToProcess(Operation.ReadFile(srcFile)),
                fileAccessManifest: fam);

            var result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode); // Only because FailUnexpectedFileAccesses = false
            XAssert.IsNull(result.FileAccesses); // We aren't reporting file accesses (just violations)
            XAssert.IsNotNull(result.AllUnexpectedFileAccesses);
            XAssert.IsTrue(result.AllUnexpectedFileAccesses.Count > 0);

            AssertReportedAccessesContains(
                Context.PathTable,
                result.AllUnexpectedFileAccesses,
                GetFileAccessForReadFileOperation(
                    srcFile.Path,
                    result.AllUnexpectedFileAccesses.FirstOrDefault().Process,
                    denied: true,
                    explicitlyReported: true));
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true, Skip = "Flaky: Weak USN can change")]
        public async Task ReportSingleUnexpectedUsnAccess()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var pt = new PathTable();
                string tempFileName = tempFiles.GetUniqueFileName();
                File.WriteAllText(tempFileName, "Success");
                Usn usn;
                using (FileStream fs = File.OpenRead(tempFileName))
                {
                    MiniUsnRecord? maybeUsn = FileUtilities.ReadFileUsnByHandle(fs.SafeFileHandle);
                    XAssert.IsTrue(maybeUsn.HasValue, "USN journal is either disabled or not supported by the volume");
                    usn = maybeUsn.Value.Usn;
                }

                AbsolutePath tempFilePath = AbsolutePath.Create(pt, tempFileName);
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, CmdHelper.CmdX64, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = "/d /c type " + CommandLineEscaping.EscapeAsCommandLineWord(tempFileName),
                    };
                info.FileAccessManifest.ReportFileAccesses = false;
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;
                info.FileAccessManifest.AddPath(tempFilePath, values: FileAccessPolicy.AllowRead, mask: FileAccessPolicy.MaskNothing, expectedUsn: new Usn(usn.Value - 1));

                SandboxedProcessResult result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode); // Only because FailUnexpectedFileAccesses = false
                XAssert.AreEqual(string.Empty, (await result.StandardError.ReadValueAsync()).Trim());
                XAssert.IsNull(result.FileAccesses); // We aren't reporting file accesses (just violations)
                ReportedProcess reportedProcess = result.AllUnexpectedFileAccesses.FirstOrDefault().Process;

                ReportedFileAccess rfa = ReportedFileAccess.Create(
                    ReportedFileOperation.CreateFile,
                    reportedProcess,
                    RequestedAccess.Read,
                    FileAccessStatus.Allowed,
                    true,
                    0,
                    0,
                    usn,
                    DesiredAccess.GENERIC_READ,
                    ShareMode.FILE_SHARE_READ | ShareMode.FILE_SHARE_WRITE,
                    CreationDisposition.CREATE_NEW | CreationDisposition.CREATE_ALWAYS,
                    FlagsAndAttributes.FILE_ATTRIBUTE_NORMAL,
                    tempFilePath);

                AssertReportedAccessesContains(pt, result.ExplicitlyReportedFileAccesses, rfa);
            }
        }

        [Fact]
        public async Task ReportGeneralUnexpectedAccess()
        {
            var srcFile = CreateSourceFile();

            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.ReportUnexpectedFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;

            var info = ToProcessInfo(
                ToProcess(Operation.ReadFile(srcFile)),
                fileAccessManifest: fam);

            var result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsNotNull(result.FileAccesses);
            XAssert.IsNotNull(result.AllUnexpectedFileAccesses);

            ReportedFileAccess rfa = GetFileAccessForReadFileOperation(
                srcFile.Path,
                result.FileAccesses.First().Process,
                denied: true,
                explicitlyReported: false);

            AssertReportedAccessesContains(Context.PathTable, result.FileAccesses, rfa);
            AssertReportedAccessesContains(Context.PathTable, result.AllUnexpectedFileAccesses, rfa);
        }

        [Fact]
        public async Task ReportGeneralUnexpectedAccessWithRequestedWriteAccess()
        {
            var outFile = CreateOutputFileArtifact();

            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.ReportUnexpectedFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;

            var info = ToProcessInfo(
                ToProcess(Operation.WriteFile(outFile, doNotInfer: true)),
                fileAccessManifest: fam);

            var result = await RunProcess(info);
            XAssert.AreEqual(0, result.ExitCode);
            XAssert.IsNotNull(result.FileAccesses);

            ReportedFileAccess rfa = GetFileAccessForWriteFileOperation(
                outFile.Path,
                result.FileAccesses.FirstOrDefault().Process,
                denied: true,
                explicitlyReported: false);
            AssertReportedAccessesContains(Context.PathTable, result.FileAccesses, rfa);
            AssertReportedAccessesContains(Context.PathTable, result.AllUnexpectedFileAccesses, rfa);
        }

        [FactIfSupported(requiresLinuxBasedOperatingSystem: true)]
        public async Task OperationErrorsAreReportedOnLinux()
        {
            var existentFile = CreateSourceFile();

            FileAccessManifest CreateManifest() => new FileAccessManifest(Context.PathTable)
            {
                ReportFileAccesses = true,
                FailUnexpectedFileAccesses = false,
                ExplicitlyReportDirectoryProbes = true,
            };

            var fam = CreateManifest();

            // Pick a random operation (create directory) and make sure we perform it on an 
            // existing file
            var info = ToProcessInfo(
                ToProcess(
                    Operation.CreateDir(existentFile)
                ),
                fileAccessManifest: fam);

            var result = await RunProcess(info);

            if (UsingEBPFSandbox)
            {
                // Under EBPF we don't see a create directory failure but an existent probe on the directory (the create dir operation
                // doesn't even get called)
                result.FileAccesses.Single(fa => 
                    fa.Operation == ReportedFileOperation.Probe &&
                    fa.ManifestPath == existentFile.Path);
            }
            else
            {
                // We should get a report where we see the creation attemp that results in a file exists error
                result.FileAccesses.Single(fa => 
                    fa.Operation == ReportedFileOperation.CreateDirectory && 
                    fa.Error == (uint) global::BuildXL.Interop.Unix.IO.Errno.EEXIST);
            }

            // Now perform the same operation but in a way it should succeed
            fam = CreateManifest();
            info = ToProcessInfo(
                ToProcess(
                    Operation.CreateDir(FileArtifact.CreateSourceFile(CreateUniqueSourcePath()))
                ),
                fileAccessManifest: fam);

            result = await RunProcess(info);

            // We should get a report where we see the creation attemp with a successful error code
            result.FileAccesses.Single(fa => 
                fa.Operation == ReportedFileOperation.CreateDirectory && 
                fa.Error == 0);
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task IgnoreInvalidPathRead()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var pt = new PathTable();
                string tempDirName = tempFiles.RootDirectory;

                AbsolutePath tempDirPath = AbsolutePath.Create(pt, tempDirName);
                var info =
                    new SandboxedProcessInfo(pt, tempFiles, CmdHelper.CmdX64, disableConHostSharing: false, loggingContext: LoggingContext)
                    {
                        // Adding \|Bad bit| to the end should result in ERROR_INVALID_NAME. The ^ hats are for cmd escaping. Note that type eats quotes, so we can't try those.
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments =
                            "/d /c type " + CommandLineEscaping.EscapeAsCommandLineWord(tempDirName) +
                            "\\^|Bad bit^| 2>nul || (echo Nope & exit /b 0)",
                    };

                info.FileAccessManifest.AddScope(
                    AbsolutePath.Invalid,
                    FileAccessPolicy.MaskNothing,
                    FileAccessPolicy.AllowAll); // Ignore everything outside of the temp directory
                info.FileAccessManifest.AddScope(
                    tempDirPath,
                    FileAccessPolicy.MaskAll,
                    FileAccessPolicy.AllowReadIfNonexistent | FileAccessPolicy.ReportAccess);

                // A real access would be reported, but a bad path should be ignored.
                var result = await RunProcess(info);

                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual("Nope", (await result.StandardOutput.ReadValueAsync()).Trim());
                XAssert.AreEqual(string.Empty, (await result.StandardError.ReadValueAsync()).Trim());

                AssertReportedAccessesIsEmpty(pt, result.AllUnexpectedFileAccesses);

                // Note we filter this set, since cmd likes to probe all over the place.
                AssertReportedAccessesIsEmpty(pt, result.ExplicitlyReportedFileAccesses.Where(access => access.GetPath(pt).Contains("Bad")));
            }
        }

        [Fact]
        public async Task StartFileDoesNotExist()
        {
            if (OperatingSystemHelper.IsUnixOS)
            {
                // On Linux we don't require that the process exists ahead of time.  Instead,
                // we run a shell (e.g., /bin/sh) and then exec that process from the shell.
                // The actual process executable may be a path relative to a virtual filesystem
                // root in which the process will be executing, so the executable need not exist
                // now and it can still be fetched dynamically (by the virtual file system) once
                // the shell starts executing.
                return;
            }

            var pt = new PathTable();
            var info = new SandboxedProcessInfo(pt, this, "DoesNotExistIHope", disableConHostSharing: false, sandboxConnection: GetEBPFAwareSandboxConnection(), loggingContext: LoggingContext)
            {
                PipSemiStableHash = 0,
                PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
            };
            info.FileAccessManifest.PipId = 1;

            try
            {
                await StartProcessAsync(info);
            }
            catch (BuildXLException ex)
            {
                string logMessage = ex.LogEventMessage;
                int errorCode = ex.LogEventErrorCode;
                XAssert.IsTrue(logMessage.Contains("Process creation failed"), "Missing substring in {0}", logMessage);
                XAssert.IsTrue(errorCode == 0x2 || errorCode == 0x3, "Expected ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND: {0}", errorCode);
                return;
            }

            XAssert.Fail("Expected BuildXLException due to process creation failure");
        }

        [Fact]
        public async Task TempAccessesAreUnexpectedByDefault()
        {
            var outFile = CreateOutputFileArtifact(root: TemporaryDirectory, prefix: "not.allowed");
            var info = ToProcessInfo(ToProcess(Operation.WriteFile(outFile)));
            var result = await RunProcess(info);
            XAssert.IsNotNull(result.AllUnexpectedFileAccesses);
            XAssert.IsTrue(
                result.AllUnexpectedFileAccesses.Any(a => a.GetPath(Context.PathTable) == outFile.Path.ToString(Context.PathTable)),
                "Expected to see unexpected file access into restricted temp folder ({0}), got: {1}",
                outFile.Path.ToString(Context.PathTable),
                string.Join(Environment.NewLine, result.AllUnexpectedFileAccesses.Select(p => p.GetPath(Context.PathTable))));
        }

        /// <summary>
        /// Tests that FileAccessManifest.ReportProcessArgs option controls whether the
        /// command line arguments of all launched processes will be captured and reported
        /// </summary>
        [TheoryIfSupported(requiresWindowsOrLinuxOperatingSystem: true)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ReportProcessCommandLineArgs(bool reportProcessArgs)
        {
            const string echoMessage = "test";

            var info = GetEchoProcessInfo(echoMessage);
            info.FileAccessManifest.ReportProcessArgs = reportProcessArgs;
            info.DiagnosticsEnabled = true;

            var result = await RunProcess(info);
            await CheckEchoProcessResult(result, echoMessage);

            // validate the results: we are expecting 1 process with command line args
            var launchedProcesses = ExcludeInjectedOnes(result.Processes).ToList();
            // But with EBPF we get a clone report on the launcher as well
            XAssert.AreEqual(UsingEBPFSandbox? 2 : 1, launchedProcesses.Count, 
                $"The number of processes launched is not correct : {string.Join(",", launchedProcesses.Select(p => $"[{p.ProcessId}]{p.Path}"))}");
            var expectedReportedArgs = reportProcessArgs
                ? info.GetCommandLine()
                : string.Empty;
#if NETCOREAPP
            if (reportProcessArgs && OperatingSystemHelper.IsUnixOS)
            {
                // Unix reports parsed argv values rather than the launch command line's quoting.
                expectedReportedArgs = info.FileName + " " + string.Join(
                    " ",
                    CommandLineEscaping.SplitArguments(info.Arguments, useWindowsRules: false).Select(arg => arg.Value.ToString()));
            }
#endif
            XAssert.AreEqual(
                expectedReportedArgs,
                // For EBPF, the first process is always the injected one from the launcher. We need to look at the second one.
                launchedProcesses[UsingEBPFSandbox? 1 : 0].ProcessArgs,
                "The captured processes arguments are incorrect");
        }

        [Theory]
        [InlineData("$hi")]
        [InlineData("${hi}")]
        [InlineData("$(hi)")]
        [InlineData("`hi`")]
        [InlineData("` hi `")]
        [InlineData("\"hi\"")]
        [InlineData("\" hi \"")]
        [InlineData("'hi'")]
        [InlineData("' hi '")]
        [InlineData("# hi")]
        [InlineData("#hi")]
        public async Task TestCmdLineArgEscaping(string echoMessage)
        {
            var info = GetEchoProcessInfo(echoMessage);
            var result = await RunProcess(info);
            await CheckEchoProcessResult(result, echoMessage);
        }

        [FactIfSupported(requiresUnixBasedOperatingSystem: true)]
        public async Task TrackVForkAsync()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string tempFileName = tempFiles.GetUniqueFileName();
                var pt = new PathTable();
                var info =
                    // 'time' uses vfork on macOS
                    new SandboxedProcessInfo(pt, tempFiles, "/usr/bin/time", disableConHostSharing: false, sandboxConnection: GetEBPFAwareSandboxConnection(), loggingContext: LoggingContext)
                    {
                        PipSemiStableHash = 0,
                        PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                        Arguments = $"/usr/bin/touch {tempFileName}",
                    };
                info.FileAccessManifest.PipId = GetNextPipId();
                info.FileAccessManifest.ReportFileAccesses = true;
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;

                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.IsNotNull(result.FileAccesses);

                // Restrict reports to those of type 'Process' and 'ProcessExit', then
                // create a mapping from operation type to reported paths for that operation
                var ProcessOperations = new[] { ReportedFileOperation.Process, ReportedFileOperation.ProcessExit };
                Dictionary<ReportedFileOperation, HashSet<string>> op2paths = result
                    .FileAccesses
                    .Where(report => ProcessOperations.Contains(report.Operation))
                    .GroupBy(report => report.Operation)
                    .ToDictionary(
                        grp => grp.Key,
                        grp => grp
                            .Select(report => report.GetPath(pt))
                            .Select(Path.GetFileName)
                            .ToHashSet());

                // assert both 'Process' and 'ProcessExit' operations have been reported
                XAssert.Contains(op2paths.Keys, ReportedFileOperation.Process, ReportedFileOperation.ProcessExit);

                // assert both 'time' and 'touch' processes have been reported
                if (UsingEBPFSandbox)
                {
                    // For EBPF there is not clone event for 'touch'. This clone event is injected
                    // for the interpose case as part of doing exec (but it is not a real one)
                    XAssert.Contains(op2paths[ReportedFileOperation.Process], "time");
                }
                else
                {
                    XAssert.Contains(op2paths[ReportedFileOperation.Process], "time", "touch");
                }
                XAssert.Contains(op2paths[ReportedFileOperation.ProcessExit], "time", "touch");

                // assert that all accesses to 'tempFileName' were done by the 'touch' process
                var accessesToTempFile = result
                    .FileAccesses
                    .Where(report => report.GetPath(pt) == tempFileName)
                    .Select(report => report.Process.Path)
                    .Select(Path.GetFileName)
                    .Distinct()
                    .ToList();
                XAssert.SetEqual(accessesToTempFile, new[] { "touch" });
            }
        }

        [Fact]
        public async Task TrackRenameFileAsync()
        {
            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;

            var source = CreateSourceFile();
            // Create the artifact without the backing file
            var dest = FileArtifact.CreateSourceFile(CreateUniqueSourcePath(SourceRootPrefix));


            var info = ToProcessInfo(
                ToProcess(new Operation[]
                    {
                        Operation.Rename(source, dest),
                    }),
                fileAccessManifest: fam);

            var result = await RunProcess(info);

            // We should get two writes, for source and destination
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == source.Path.ToString(Context.PathTable));
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == dest.Path.ToString(Context.PathTable));
        }

        [Fact]
        public async Task TrackRenameDirectoryAsync()
        {
            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;
            fam.EnforceAccessPoliciesOnDirectoryCreation = true;

            // Create two files under a directory
            var sourceDir = CreateUniqueDirectory();
            var nestedFileA = sourceDir.Combine(Context.PathTable, "fileA");
            var nestedFileB = sourceDir.Combine(Context.PathTable, "fileB");
            File.WriteAllText(nestedFileA.ToString(Context.PathTable), "fileA");
            File.WriteAllText(nestedFileB.ToString(Context.PathTable), "fileB");

            var dest = FileArtifact.CreateSourceFile(CreateUniqueSourcePath(SourceRootPrefix));

            var info = ToProcessInfo(
                ToProcess(new Operation[]
                    {
                        Operation.Rename(DirectoryArtifact.CreateWithZeroPartialSealId(sourceDir), dest),
                    }),
                fileAccessManifest: fam);

            var result = await RunProcess(info);

            // We should get writes for all sources, since they are being removed
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == nestedFileA.ToString(Context.PathTable));
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == nestedFileB.ToString(Context.PathTable));

            // And we should also get writes for all the destination paths
            var destA = dest.Path.Combine(Context.PathTable, nestedFileA.GetName(Context.PathTable));
            var destB = dest.Path.Combine(Context.PathTable, nestedFileB.GetName(Context.PathTable));
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == destA.ToString(Context.PathTable));
            result.AllUnexpectedFileAccesses.Single(fa => fa.RequestedAccess.HasFlag(RequestedAccess.Write) && fa.GetPath(Context.PathTable) == destB.ToString(Context.PathTable));
        }

        [FactIfSupported(requiresUnixBasedOperatingSystem: true)]
        public async Task ForkedProcessIsReportedWithRightPid()
        {
            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;

            var info = ToProcessInfo(
                ToProcess(new Operation[]
                    {
                        Operation.Spawn(Context.PathTable, waitToFinish: true, Operation.WriteFile(CreateOutputFileArtifact())),
                        Operation.WriteFile(CreateOutputFileArtifact()),
                    }),
                fileAccessManifest: fam);

            var result = await RunProcess(info);
            
            // Retrieve the pids of the fork process reports
            var processReportsPids = result.FileAccesses.Where(fa =>
                fa.Operation == ReportedFileOperation.Process).Select(fa => fa.Process.ProcessId).Distinct();

            // We should see two different pids (root and spawned processes)
            // For EBPF we see one extra fork for the ebpf launcher
            XAssert.AreEqual(UsingEBPFSandbox? 3 : 2, processReportsPids.Count());
        }

        [FactIfSupported(requiresLinuxBasedOperatingSystem: true)]
        public async Task VForkedProcessIsDetected()
        {
            var fam = new FileAccessManifest(Context.PathTable);
            fam.ReportFileAccesses = true;
            fam.FailUnexpectedFileAccesses = false;

            var info = ToProcessInfo(
                ToProcess(new Operation[]
                    {
                        Operation.SpawnWithVFork(Context.PathTable, waitToFinish: true, Operation.WriteFile(CreateOutputFileArtifact())),
                        Operation.WriteFile(CreateOutputFileArtifact()),
                    }),
                fileAccessManifest: fam);

            var result = await RunProcess(info);

            // We should get a message about detecting vfork
            m_eventListener.GetLogMessagesForEventId((int)global::BuildXL.Processes.Tracing.LogEventId.LogDetoursDebugMessage).First(message => message.Contains("vforkSpawn"));

            // Retrieve the pids of the process reports
            var processReportsPids = result.FileAccesses.Where(fa =>
                fa.Operation == ReportedFileOperation.Process).Select(fa => fa.Process.ProcessId).Distinct();

            // We should see three different pids: root - the test process -, vforkSpawn, and the test process again)
            // For the case of EBPF, we also see the launcher process
            XAssert.AreEqual(UsingEBPFSandbox ? 4 : 3, processReportsPids.Count());
        }

        private void AssertReportedAccessesIsEmpty(PathTable pathTable, IEnumerable<ReportedFileAccess> result)
        {
            if (result == null || !result.Any())
            {
                return;
            }

            var message = new StringBuilder();
            message.AppendLine("Expected an empty set of reported accesses.");

            message.AppendLine("These were actually reported:");
            foreach (ReportedFileAccess actual in result)
            {
                message.AppendFormat("\t{0} : {1}\n", actual.GetPath(pathTable), actual.Describe());
            }

            XAssert.Fail(message.ToString());
        }

        private void AssertReportedAccessesContains(PathTable pathTable, IEnumerable<ReportedFileAccess> result, ReportedFileAccess rfa)
        {
            IEqualityComparer<ReportedFileAccess> comparer = OperatingSystemHelper.IsUnixOS
                ? new RelaxedReportedFileAccessComparer(Context.PathTable)
                : EqualityComparer<ReportedFileAccess>.Default;
            if (result.Contains(rfa, comparer))
            {
                return;
            }

            var rfaPath = rfa.GetPath(pathTable);
            var rfaDescribe = rfa.Describe();
            var message = new StringBuilder();
            message.Append($"Expected the following access: {rfaPath}: {rfaDescribe}{Environment.NewLine}");
            message.Append($"These were actually reported (same manifest path):{Environment.NewLine}");
            foreach (ReportedFileAccess actual in result)
            {
                var actualPath = actual.GetPath(pathTable);
                var actualDescribe = actual.Describe();
                if (actualPath == rfaPath)
                {
                    if (actualDescribe == rfaDescribe)
                    {
                        return;
                    }

                    message.Append($"\t{actualPath}: {actualDescribe}{Environment.NewLine}");
                }
            }

            message.AppendLine("(others; different manifest path):");
            foreach (ReportedFileAccess actual in result)
            {
                var actualPath = actual.GetPath(pathTable);
                if (actualPath != rfaPath)
                {
                    message.Append($"\t{actualPath}: {actual.Describe()}{Environment.NewLine}");
                }
            }

            XAssert.Fail(message.ToString());
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task CheckPreloadedDll()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

                string nulFileName = Path.Combine(windowsDirectory, "nul");
                var pt = new PathTable();
                var info = CreateCmdSandboxedProcessInfo(pt, tempFiles, nulFileName);
                info.FileAccessManifest.IgnorePreloadedDlls = false;

                AddCmdDependencies(pt, info);
                var result = await RunProcess(info);
                XAssert.AreEqual(0, result.ExitCode);
                XAssert.AreEqual(0, result.AllUnexpectedFileAccesses.Count); // In our tests we use the shared conhost, so for this test nothing extra was loaded in the reused test.
            }
        }

        [Theory(Skip = "Flaky test. Work item - 1950089")]
        [MemberData(nameof(TruthTable.GetTable), 3, MemberType = typeof(TruthTable))]
        public async Task HandleHardNativeCrash(bool shouldParentCrash, bool shouldChildCrash, bool waitForChildToFinish)
        {
            var outFile = CreateOutputFileArtifact();
            var info = ToProcessInfo(ToProcess(
                Operation.WriteFile(outFile),
                Operation.Spawn(Context.PathTable, waitToFinish: waitForChildToFinish,
                    shouldChildCrash ? Operation.CrashHardNative() : Operation.Echo("Child :: not crashing")),
                shouldParentCrash
                    ? Operation.CrashHardNative()
                    : Operation.Echo("Parent :: not crashing")));

            var result = await RunProcess(info);
            var msg =
                $"Code: {result.ExitCode}, Killed: {result.Killed}, Num Survivors: {result.SurvivingChildProcesses?.Count()}, Stdout:{Environment.NewLine}" +
                await result.StandardOutput.ReadValueAsync();
            TestOutput.WriteLine(msg);

            XAssert.IsFalse(result.Killed);
            XAssert.IsNull(result.SurvivingChildProcesses);
            if (shouldParentCrash)
            {
                XAssert.AreNotEqual(0, result.ExitCode);
            }
            else
            {
                XAssert.AreEqual(0, result.ExitCode);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("LD_PRELOAD=")]
        // CODESYNC:  bxl_observer.hpp
        [InlineData("__BUILDXL_FAM_PATH=")]
        [InlineData("__BUILDXL_DETOURS_PATH=")]
        [InlineData("__BUILDXL_ROOT_PID=")]
        [InlineData("LD_PRELOAD=\0__BUILDXL_FAM_PATH=\0__BUILDXL_DETOURS_PATH=\0__BUILDXL_ROOT_PID=")]
        public async Task TestChildProcessWasDetouredLibAsync(string envVarToReset)
        {
            if (!OperatingSystemHelper.IsLinuxOS)
            {
                return;
            }

            var parentInput = CreateSourceFile();
            var childInput = CreateSourceFile();
            var grandChildInput = CreateSourceFile();

            var info = ToProcessInfo(ToProcess(
                new Operation[]
                {
                    Operation.ReadFile(parentInput),
                    Operation.SpawnWithEnvs(
                        Context.PathTable,
                        true,
                        new Operation[]
                        {
                            Operation.ReadFile(childInput),
                            Operation.Spawn(
                                Context.PathTable,
                                true,
                                new Operation[]
                                {
                                    Operation.ReadFile(grandChildInput)
                                })
                        },
                        envVarToReset)
                }));
            info.FileAccessManifest.ReportFileAccesses = true;
            var result = await RunProcess(info);   
            XAssert.AreEqual(0, result.ExitCode);

            var observedAccesses = result.FileAccesses
                .Select(reportedAccess => AbsolutePath.TryCreate(Context.PathTable, reportedAccess.GetPath(Context.PathTable), out AbsolutePath result) ? result : AbsolutePath.Invalid)
                .ToArray();

            // WIth EBPF we see an extra process event that belongs to the launcher
            XAssert.AreEqual(UsingEBPFSandbox? 4 : 3, result.Processes.Count, "The parent and child process should have been detoured.");

            // We should see the access that happens on the main test process
            XAssert.IsTrue(observedAccesses.Contains(parentInput.Path), "Input file of parent process should have been observed");
            // We should see the access that happens on the spawned child process
            XAssert.IsTrue(observedAccesses.Contains(childInput.Path), "Input file of child process should have been observed");
            // We should see the access that happens on the spawned grandchild process
            XAssert.IsTrue(observedAccesses.Contains(grandChildInput.Path), "Input file of grandchild process should have been observed");
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task VerifyOpenedFileOrDirectoryAttributesWithFiles()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var pathTable = new PathTable();
                var tempRootDir = AbsolutePath.Create(pathTable, tempFiles.RootDirectory);
                var fileToBeCreated = tempFiles.GetUniqueFileName();
                var fileToBeDeleted = tempFiles.GetUniqueFileName();
                var arguments = $"/d /c echo test > {fileToBeCreated} & del {fileToBeDeleted}";

                File.WriteAllText(fileToBeDeleted, "delete");

                await ExecuteAndAssertOpenedFileOrDirectoryAttributeTest(isDirectory: false, tempRootDir, arguments, pathTable, tempFiles);
            }
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task VerifyOpenedFileOrDirectoryAttributesWithDirectories()
        {
            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                var pathTable = new PathTable();
                var tempRootDir = AbsolutePath.Create(pathTable, tempFiles.RootDirectory);
                var directoryToBeCreated = tempFiles.GetUniqueDirectoryWithoutCreate();
                var directoryToBeDeleted = tempFiles.GetUniqueDirectory();
                var arguments = $"/d /c mkdir {directoryToBeCreated} & rmdir {directoryToBeDeleted}";

                await ExecuteAndAssertOpenedFileOrDirectoryAttributeTest(isDirectory: true, tempRootDir, arguments, pathTable, tempFiles);
            }
        }

        [TheoryIfSupported(requiresWindowsBasedOperatingSystem: true)]
        [MemberData(nameof(CmdExeLocationsData))]
        public async Task VerifyExternallyProvidedJobObjectNotDisposed(string cmdExeLocation)
        {
            var echoMessage = "Success";
            using var tempFiles = new TempFileStorage(canGetFileNames: false);
            var pt = new PathTable();
            using var jobObject = new JobObject(null);
            var info =
                new SandboxedProcessInfo(pt, tempFiles, cmdExeLocation, disableConHostSharing: false, loggingContext: LoggingContext)
                {
                    PipSemiStableHash = 0,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                    Arguments = "/d /c echo " + echoMessage,
                    WorkingDirectory = string.Empty,
                    DiagnosticsEnabled = true,
                    ExternallyProvidedJobObject = jobObject,
                };

            var result = await RunProcess(info);
            await CheckEchoProcessResult(result, echoMessage);

            // jobObject will throw if it is double-disposed.
        }

        [Fact]
        public void UnavailableIoAccountingIsLoggedOncePerBuild()
        {
            SandboxedProcessUnix.LogUnavailableIoAccounting(LoggingContext, isAvailable: null);
            SandboxedProcessUnix.LogUnavailableIoAccounting(LoggingContext, isAvailable: true);
            AssertVerboseEventLogged(ProcessDumperEvent.LinuxProcessIoAccountingUnavailable, count: 0);

            Parallel.For(0, 20, _ =>
                SandboxedProcessUnix.LogUnavailableIoAccounting(new LoggingContext(LoggingContext, "pip"), isAvailable: false));
            AssertVerboseEventLogged(ProcessDumperEvent.LinuxProcessIoAccountingUnavailable, count: 1);

            var nextBuild = new LoggingContext("next build");
            SandboxedProcessUnix.LogUnavailableIoAccounting(nextBuild, isAvailable: false);
            AssertVerboseEventLogged(ProcessDumperEvent.LinuxProcessIoAccountingUnavailable, count: 1);
            SandboxedProcessUnix.LogUnavailableIoAccounting(LoggingContext, isAvailable: false);
            AssertVerboseEventLogged(ProcessDumperEvent.LinuxProcessIoAccountingUnavailable, count: 0);
            AssertWarningCount();
        }

        private static ProcessResourceUsageSample? CreateResourceUsageSample(ProcessResourceUsage? usage)
        {
            return usage.HasValue ? new ProcessResourceUsageSample(usage.Value, hasIoCounters: true) : null;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        [InlineData(20)]
        public void MemoryCountersDoNotAccumulateSequentialChildren(int childCount)
        {
            // Assume
            const ulong BytesPerMebibyte = 1024 * 1024;
            // Every sample has the 2 MiB parent and one 4 MiB child, so both the peak and mean are 6 MiB.
            const ulong ExpectedPeakWorkingSetBytes = 6 * BytesPerMebibyte;
            const ulong ExpectedAverageWorkingSetBytes = 6 * BytesPerMebibyte;
            // Lifetime accounting retains the parent and every child, even after each sequential child exits.
            int expectedRetainedProcessCount = childCount + 1;
            // Synthetic CPU time is 100 ms for the parent, counted once, plus 10 ms per child; no clock is measured.
            ulong expectedTotalUserTimeMs = 100UL + (ulong)childCount * 10;
            // Each synthetic child contributes three writes; the parent contributes none.
            ulong expectedTotalWriteOperations = (ulong)childCount * 3;

            var processResourceUsage = new Dictionary<string, ProcessResourceUsage>();
            var workingSet = new Aggregation();
            var parent = new ProcessResourceUsage
            {
                ProcessId = 1,
                Name = "parent",
                WorkingSetSize = 2 * BytesPerMebibyte,
                PeakWorkingSetSize = 64 * BytesPerMebibyte,
                UserTimeMs = 100,
            };
            var samples = Enumerable.Range(0, childCount).Select(i => new ProcessResourceUsage?[]
            {
                parent,
                new ProcessResourceUsage
                {
                    ProcessId = i + 2,
                    Name = "child",
                    WorkingSetSize = 4 * BytesPerMebibyte,
                    PeakWorkingSetSize = 64 * BytesPerMebibyte,
                    UserTimeMs = 10,
                    DiskWriteOps = 3,
                },
            });

            // Act
            ProcessMemoryCounters memoryCounters = default;
            foreach (var sample in samples)
            {
                memoryCounters = SandboxedProcessUnix.UpdateResourceUsage(sample.Select(CreateResourceUsageSample), processResourceUsage, workingSet);
            }

            // Assert
            XAssert.AreEqual(ExpectedPeakWorkingSetBytes, memoryCounters.PeakWorkingSet);
            XAssert.AreEqual(ExpectedAverageWorkingSetBytes, memoryCounters.AverageWorkingSet);
            XAssert.AreEqual(expectedRetainedProcessCount, processResourceUsage.Count);
            XAssert.AreEqual(expectedTotalUserTimeMs, processResourceUsage.Values.Aggregate(0UL, (total, usage) => total + usage.UserTimeMs));
            XAssert.AreEqual(expectedTotalWriteOperations, processResourceUsage.Values.Aggregate(0UL, (total, usage) => total + usage.DiskWriteOps));
        }

        [Fact]
        public void MemoryCountersMeasureConcurrentTreeSamples()
        {
            // Assume
            const ulong BytesPerMebibyte = 1024 * 1024;
            // The three live-tree totals are 6, 18, and 6 MiB: peak 18 MiB and mean (6 + 18 + 6) / 3 = 10 MiB.
            const ulong ExpectedPeakWorkingSetBytes = 18 * BytesPerMebibyte;
            const ulong ExpectedAverageWorkingSetBytes = 10 * BytesPerMebibyte;
            const int ExpectedSampleCount = 3;

            var processResourceUsage = new Dictionary<string, ProcessResourceUsage>();
            var workingSet = new Aggregation();
            var parent = new ProcessResourceUsage { ProcessId = 1, Name = "parent", WorkingSetSize = 2 * BytesPerMebibyte };
            var samples = new[]
            {
                new ProcessResourceUsage?[]
                {
                    parent,
                    new ProcessResourceUsage { ProcessId = 2, Name = "child", WorkingSetSize = 4 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                },
                new ProcessResourceUsage?[]
                {
                    parent,
                    new ProcessResourceUsage { ProcessId = 2, Name = "child", WorkingSetSize = 6 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                    new ProcessResourceUsage { ProcessId = 3, Name = "child", WorkingSetSize = 10 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                },
                new ProcessResourceUsage?[]
                {
                    parent,
                    null,
                    new ProcessResourceUsage { ProcessId = 3, Name = "child", WorkingSetSize = 4 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                },
            };

            // Act
            ProcessMemoryCounters memoryCounters = default;
            foreach (var sample in samples)
            {
                memoryCounters = SandboxedProcessUnix.UpdateResourceUsage(sample.Select(CreateResourceUsageSample), processResourceUsage, workingSet);
            }

            // Assert
            XAssert.AreEqual(ExpectedPeakWorkingSetBytes, memoryCounters.PeakWorkingSet);
            XAssert.AreEqual(ExpectedAverageWorkingSetBytes, memoryCounters.AverageWorkingSet);
            XAssert.AreEqual(ExpectedSampleCount, workingSet.Count);
        }

        [Fact]
        public void MemoryCountersIgnoreDuplicatePidsAndMissingSamples()
        {
            // Assume
            const ulong BytesPerMebibyte = 1024 * 1024;
            // Both names identify the same 4 MiB process, so the valid sample's peak and mean remain 4 MiB.
            const ulong ExpectedPeakWorkingSetBytes = 4 * BytesPerMebibyte;
            const ulong ExpectedAverageWorkingSetBytes = 4 * BytesPerMebibyte;
            // Neither an empty enumeration nor an unreadable process adds a zero-valued memory sample.
            const int ExpectedSampleCount = 1;
            // Lifetime accounting retains both (1, beforeExec) and (1, afterExec) PID/name records.
            const int ExpectedRetainedProcessCount = 2;

            var processResourceUsage = new Dictionary<string, ProcessResourceUsage>();
            var workingSet = new Aggregation();
            var sample = new ProcessResourceUsage?[]
            {
                new ProcessResourceUsage { ProcessId = 1, Name = "beforeExec", WorkingSetSize = 4 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                new ProcessResourceUsage { ProcessId = 1, Name = "afterExec", WorkingSetSize = 4 * BytesPerMebibyte, PeakWorkingSetSize = 64 * BytesPerMebibyte },
                null,
            };
            var emptySample = Array.Empty<ProcessResourceUsage?>();
            // A process was enumerated, but its usage could not be read (for example, it exited during collection).
            var unreadableProcessSample = new ProcessResourceUsage?[] { null };

            // Act
            SandboxedProcessUnix.UpdateResourceUsage(sample.Select(CreateResourceUsageSample), processResourceUsage, workingSet);
            SandboxedProcessUnix.UpdateResourceUsage(emptySample.Select(CreateResourceUsageSample), processResourceUsage, workingSet);
            var memoryCounters = SandboxedProcessUnix.UpdateResourceUsage(unreadableProcessSample.Select(CreateResourceUsageSample), processResourceUsage, workingSet);

            // Assert
            XAssert.AreEqual(ExpectedPeakWorkingSetBytes, memoryCounters.PeakWorkingSet);
            XAssert.AreEqual(ExpectedAverageWorkingSetBytes, memoryCounters.AverageWorkingSet);
            XAssert.AreEqual(ExpectedSampleCount, workingSet.Count);
            XAssert.AreEqual(ExpectedRetainedProcessCount, processResourceUsage.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UnavailableIoCountersPreservePreviousMeasurements(bool hasPreviousSample)
        {
            var processResourceUsage = new Dictionary<string, ProcessResourceUsage>();
            var workingSet = new Aggregation();
            var previous = new ProcessResourceUsage
            {
                ProcessId = 1,
                Name = "process",
                UserTimeMs = 10,
                SystemTimeMs = 20,
                WorkingSetSize = 1024,
                DiskReadOps = 3,
                DiskBytesRead = 4096,
                DiskWriteOps = 5,
                DiskBytesWritten = 8192,
            };
            if (hasPreviousSample)
            {
                SandboxedProcessUnix.UpdateResourceUsage(
                    new ProcessResourceUsageSample?[] { new ProcessResourceUsageSample(previous, hasIoCounters: true) },
                    processResourceUsage,
                    workingSet);
            }

            var update = new ProcessResourceUsage
            {
                ProcessId = previous.ProcessId,
                Name = previous.Name,
                UserTimeMs = 30,
                SystemTimeMs = 40,
                WorkingSetSize = 2048,
            };
            var memoryCounters = SandboxedProcessUnix.UpdateResourceUsage(
                new ProcessResourceUsageSample?[] { new ProcessResourceUsageSample(update, hasIoCounters: false) },
                processResourceUsage,
                workingSet);

            var retained = processResourceUsage["1-process"];
            XAssert.AreEqual(update.UserTimeMs, retained.UserTimeMs);
            XAssert.AreEqual(update.SystemTimeMs, retained.SystemTimeMs);
            XAssert.AreEqual(update.WorkingSetSize, retained.WorkingSetSize);
            XAssert.AreEqual(update.WorkingSetSize, memoryCounters.PeakWorkingSet);
            XAssert.AreEqual(hasPreviousSample ? previous.DiskReadOps : 0UL, retained.DiskReadOps);
            XAssert.AreEqual(hasPreviousSample ? previous.DiskBytesRead : 0UL, retained.DiskBytesRead);
            XAssert.AreEqual(hasPreviousSample ? previous.DiskWriteOps : 0UL, retained.DiskWriteOps);
            XAssert.AreEqual(hasPreviousSample ? previous.DiskBytesWritten : 0UL, retained.DiskBytesWritten);

            update.DiskReadOps = 7;
            update.DiskBytesRead = 16384;
            update.DiskWriteOps = 9;
            update.DiskBytesWritten = 32768;
            SandboxedProcessUnix.UpdateResourceUsage(
                new ProcessResourceUsageSample?[] { new ProcessResourceUsageSample(update, hasIoCounters: true) },
                processResourceUsage,
                workingSet);

            retained = processResourceUsage["1-process"];
            XAssert.AreEqual(update.DiskReadOps, retained.DiskReadOps);
            XAssert.AreEqual(update.DiskBytesRead, retained.DiskBytesRead);
            XAssert.AreEqual(update.DiskWriteOps, retained.DiskWriteOps);
            XAssert.AreEqual(update.DiskBytesWritten, retained.DiskBytesWritten);
        }

        [FactIfSupported(requiresEBPFEnabled: true)]
        public async Task ExitedEbpfProcessRetainsWallClockDuration()
        {
            using var tempFiles = new TempFileStorage(canGetFileNames: true);
            var connection = GetEBPFAwareSandboxConnection();
            Assert.Equal(SandboxKind.LinuxEBPF, connection.Kind);

            var info = new SandboxedProcessInfo(new PathTable(), tempFiles, "/bin/sh", disableConHostSharing: false, loggingContext: LoggingContext)
            {
                PipSemiStableHash = 0,
                PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                Arguments = "-c \"echo done\"",
                SandboxConnection = connection,
                Timeout = TimeSpan.FromSeconds(1),
            };
            info.FileAccessManifest.PipId = GetNextPipId();
            info.FileAccessManifest.ReportFileAccesses = true;
            info.FileAccessManifest.FailUnexpectedFileAccesses = false;

            using var process = await StartProcessAsync(info);
            using var osProcess = System.Diagnostics.Process.GetProcessById(process.ProcessId);
            Assert.True(await Task.Run(() => osProcess.WaitForExit(1000)), "The eBPF process did not exit.");

            // Waiting through the OS API does not finalize AsyncProcessExecutor's exit timestamp.
            var result = await process.GetResultAsync();
            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.False(result.Killed);
            Assert.True(result.JobAccountingInformation.HasValue);
            var accounting = result.JobAccountingInformation.Value;
            int cpuPercent = ProcessPipExecutionPerformance.CalculateProcessorsInPercents(
                accounting.UserTime, accounting.KernelTime, result.PrimaryProcessTimes.TotalWallClockTime);
            int availableCpuPercent = checked(Environment.ProcessorCount * 100);
            Assert.True(cpuPercent <= availableCpuPercent,
                $"Measured CPU usage {cpuPercent}% exceeds the available {availableCpuPercent}% ({Environment.ProcessorCount} logical CPUs).");
            Assert.True(result.PrimaryProcessTimes.TotalWallClockTime > TimeSpan.Zero,
                $"The process reported zero wall-clock duration. User: {accounting.UserTime}, kernel: {accounting.KernelTime}, CPU: {cpuPercent}%.");
        }

        [FactIfSupported(requiresUnixBasedOperatingSystem: true)]
        public async Task SandboxedProcessJobAccountingInformationAsync()
        {
            if (OperatingSystemHelper.IsMacOS)
            {
                return;
            }

            using (var tempFiles = new TempFileStorage(canGetFileNames: true))
            {
                string tempFileName = tempFiles.GetUniqueFileName();
                var pt = new PathTable();
                var info = new SandboxedProcessInfo(pt, tempFiles, "/usr/bin/time", disableConHostSharing: false, loggingContext: LoggingContext)
                {
                    PipSemiStableHash = 0,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                    Arguments = $"/bin/sh -c \"sleep 1; openssl rand -out {tempFileName} 100000000; sleep 1;\"",
                };

                info.FileAccessManifest.PipId = GetNextPipId();
                info.FileAccessManifest.ReportFileAccesses = true;
                info.FileAccessManifest.FailUnexpectedFileAccesses = false;
                info.MonitoringConfig = new SandboxedProcessResourceMonitoringConfig(enabled: true, refreshInterval: TimeSpan.FromTicks(1));
                info.SandboxConnection = GetEBPFAwareSandboxConnection();

                var result = await RunProcess(info);

                XAssert.AreEqual(0, result.ExitCode);
                XAssert.IsNotNull(result.FileAccesses);
                XAssert.IsTrue(result.JobAccountingInformation.HasValue);

                /*
                    With /usr/bin/time being the root process and not tracked, we expect the following child processes to be tracked (t):

                    /usr/bin/time
                    t    /bin/sh
                    t        sleep 1
                    t        openssl
                    t        sleep 1

                    The processes can be wrappend in id/sudo invocations depending on the environemt, so we relax the
                    assertion and make sure we tracked at least four processes.
                */
                XAssert.IsTrue(result.JobAccountingInformation.Value.NumberOfProcesses >= 4);

                XAssert.IsTrue(result.JobAccountingInformation.Value.MemoryCounters.PeakWorkingSetMb > 0);
                XAssert.IsTrue(result.JobAccountingInformation.Value.MemoryCounters.AverageWorkingSetMb > 0);

                XAssert.IsTrue(result.JobAccountingInformation.Value.UserTime.Ticks > 0);
                XAssert.IsTrue(result.JobAccountingInformation.Value.KernelTime.Ticks > 0);
                XAssert.IsTrue(ProcessPipExecutionPerformance.CalculateProcessorsInPercents(result.JobAccountingInformation.Value.UserTime, result.JobAccountingInformation.Value.KernelTime, result.PrimaryProcessTimes.TotalWallClockTime) > 0);

                XAssert.IsTrue(result.JobAccountingInformation.Value.IO.ReadCounters.OperationCount > 0);
                XAssert.IsTrue(result.JobAccountingInformation.Value.IO.WriteCounters.OperationCount > 0);
            }
        }

        private async Task ExecuteAndAssertOpenedFileOrDirectoryAttributeTest(bool isDirectory, AbsolutePath tempRootDir, string cmdLineArguments, PathTable pathTable, TempFileStorage tempFiles)
        {
            var info =
                new SandboxedProcessInfo(pathTable, tempFiles, CmdHelper.CmdX64, disableConHostSharing: false, loggingContext: LoggingContext)
                {
                    PipSemiStableHash = 0,
                    PipDescription = DiscoverCurrentlyExecutingXunitTestMethodFQN(),
                    Arguments = cmdLineArguments,
                };

            info.FileAccessManifest.AddScope(
                AbsolutePath.Invalid,
                FileAccessPolicy.MaskNothing,
                FileAccessPolicy.AllowAll); // Ignore everything outside of the temp directory
            info.FileAccessManifest.AddScope(
                tempRootDir,
                mask: FileAccessPolicy.MaskNothing,
                values: FileAccessPolicy.AllowAll | FileAccessPolicy.ReportAccess); // explicitly report all accesses inside temp directory

            var result = await RunProcess(info);
            var fileAccesses = result.ExplicitlyReportedFileAccesses.ToList();

            foreach (var access in fileAccesses)
            {
                if (isDirectory)
                {
                    Assert.True(access.IsOpenedHandleDirectory(() => true));
                }
                else
                {
                    Assert.False(access.IsOpenedHandleDirectory(() => true));
                }
            }
        }

        private static ReportedFileAccess GetFileAccessForReadFileOperation(
            AbsolutePath path,
            ReportedProcess process,
            bool denied,
            bool explicitlyReported)
        {
            return ReportedFileAccess.Create(
                ReportedFileOperation.CreateFile,
                process,
                RequestedAccess.Read,
                denied ? FileAccessStatus.Denied : FileAccessStatus.Allowed,
                explicitlyReported,
                0,
                0,
                ReportedFileAccess.NoUsn,
                DesiredAccess.GENERIC_READ,
                ShareMode.FILE_SHARE_READ,
                CreationDisposition.OPEN_EXISTING,
                FlagsAndAttributes.FILE_FLAG_OPEN_NO_RECALL,
                path);
        }

        private static ReportedFileAccess GetFileAccessForWriteFileOperation(
            AbsolutePath path,
            ReportedProcess process,
            bool denied,
            bool explicitlyReported)
        {
            return ReportedFileAccess.Create(
                ReportedFileOperation.CreateFile,
                process,
                RequestedAccess.Write,
                denied ? FileAccessStatus.Denied : FileAccessStatus.Allowed,
                explicitlyReported,
                0,
                0,
                ReportedFileAccess.NoUsn,
                DesiredAccess.GENERIC_WRITE,
                ShareMode.FILE_SHARE_READ,
                CreationDisposition.OPEN_ALWAYS,
                FlagsAndAttributes.FILE_FLAG_OPEN_NO_RECALL,
                path);
        }

        private static string[] ToLines(string str)
            => str.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        #region Stall detection tests

        // These tests detect a stalled pip.
        //   - SandboxedProcessInfo gets ReportActivityTimeout (TimeSpan) and FirstReportActivityTimeout (TimeSpan, optional).
        //   - A periodic timer fires every ReportActivityTimeout (first tick after FirstReportActivityTimeout if set).
        //   - Each report updates a timestamp via Volatile.Write (no Timer.Change on the hot path).
        //   - When the timer fires, it checks elapsed time since the last report against the threshold.
        //   - If the silence exceeds the threshold: a warning is logged (audit mode, process is NOT killed).
        //   - The process continues running until the wall-clock Timeout kills it.
        //
        // FirstReportActivityTimeout handles the case where a process takes time to initialize before
        // generating any file accesses (DLL loading, network handshake, etc.).

        // ---- Core stall detection — idle process with no IO ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task IdleProcessIsDetectedAsStalled()
        {
            // A process that blocks forever without doing any file I/O.
            // In audit mode, the stall timer fires, but the process continues running
            // until the wall-clock timeout kills it.
            var info = GetInfiniteWaitProcessInfo();
            info.Timeout = TimeSpan.FromSeconds(8);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(3);

            SandboxedProcessResult result = await RunProcess(info);

            AssertVerboseEventLogged(global::BuildXL.Processes.Tracing.LogEventId.PipProcessStallDetected, allowMore: true);
        }

        // ---- Active process keeps updating the last-report timestamp ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ActiveProcessIsNotDetectedAsStalled()
        {
            // A process doing file I/O spread over time should complete normally — each file
            // access report updates the last-report timestamp, so when the periodic timer
            // fires it sees recent activity and does not log a stall event.
            var outFile1 = CreateOutputFileArtifact();
            var outFile2 = CreateOutputFileArtifact();
            var outFile3 = CreateOutputFileArtifact();
            var info = ToProcessInfo(
                ToProcess(
                    Operation.WriteFile(outFile1, "batch1"),
                    Operation.ReadFile(outFile1),
                    Operation.Sleep(2000),
                    Operation.WriteFile(outFile2, "batch2"),
                    Operation.ReadFile(outFile2),
                    Operation.Sleep(2000),
                    Operation.WriteFile(outFile3, "batch3"),
                    Operation.ReadFile(outFile3)));
            info.Timeout = TimeSpan.FromSeconds(30);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(3);

            SandboxedProcessResult result = await RunProcess(info);

            XAssert.AreEqual(0, result.ExitCode, "Process should have exited successfully");
            // No stall assertion — the framework will fail if PipProcessStallDetected was unexpectedly logged.
        }

        // ----  Parent exits, child hangs — the ESRP scenario ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task StalledChildProcessIsDetected()
        {
            // Parent spawns a child that blocks forever (no I/O), parent exits with code 0.
            // Child stays alive in the job object. After the parent completes, the child produces
            // no reports. In audit mode, stall detection fires but the process continues
            // until the wall-clock timeout.
            var info = ToProcessInfo(
                ToProcess(
                    Operation.Echo("parent starting"),
                    Operation.Spawn(Context.PathTable, waitToFinish: false, Operation.Block())));
            info.Timeout = TimeSpan.FromSeconds(8);
            info.NestedProcessTerminationTimeout = TimeSpan.FromSeconds(8);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(3);

            SandboxedProcessResult result = await RunProcess(info);

            AssertVerboseEventLogged(global::BuildXL.Processes.Tracing.LogEventId.PipProcessStallDetected, allowMore: true);
        }

        // ---- Partial IO then stall ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task ProcessThatDoesIOThenStallsIsDetected()
        {
            // A process that does some file I/O (updating the last-report timestamp) then blocks forever.
            // In audit mode, the periodic timer eventually detects the silence and logs a stall event,
            // but the process continues until the wall-clock timeout.
            var outputFile = CreateOutputFileArtifact();
            var info = ToProcessInfo(
                ToProcess(
                    Operation.WriteFile(outputFile, "partial work"),
                    Operation.ReadFile(outputFile),
                    Operation.Block()));
            info.Timeout = TimeSpan.FromSeconds(8);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(3);

            SandboxedProcessResult result = await RunProcess(info);

            AssertVerboseEventLogged(global::BuildXL.Processes.Tracing.LogEventId.PipProcessStallDetected, allowMore: true);

            // Verify the stall message contains resource metrics with non-zero values.
            // This process did file I/O before stalling, so IO counters must be non-zero.
            var messages = m_eventListener.GetLogMessagesForEventId(
                (int)global::BuildXL.Processes.Tracing.LogEventId.PipProcessStallDetected);
            XAssert.IsTrue(messages.Length > 0, "Expected at least one PipProcessStallDetected message");

            var message = messages[0];
            XAssert.IsTrue(message.Contains("CPU:"), $"Missing CPU metrics in: {message}");
            XAssert.IsTrue(message.Contains("IO:"), $"Missing IO metrics in: {message}");
            XAssert.IsTrue(message.Contains("Memory:"), $"Missing Memory metrics in: {message}");
            XAssert.IsTrue(message.Contains("Processes:"), $"Missing process count in: {message}");
            // The process did file I/O, so read ops must be non-zero.
            XAssert.IsFalse(message.Contains("IO: read 0.0 MB (0 ops), write 0.0 MB (0 ops)"), $"IO metrics are all zeros — expected non-zero values. Full message: {message}");
        }

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task WallClockTimeoutWinsOverStallTimeout()
        {
            // When the stall timeout is longer than the wall-clock timeout, the normal
            // timeout should fire first and the process should be marked as timed out, not stalled.
            var info = GetInfiniteWaitProcessInfo();
            info.Timeout = TimeSpan.FromMilliseconds(500);
            info.ReportActivityTimeout = TimeSpan.FromMinutes(5);  // Much longer than Timeout

            SandboxedProcessResult result = await RunProcess(info);

            XAssert.IsTrue(result.TimedOut, "Process should have timed out (wall-clock timeout is shorter)");
            XAssert.AreEqual(ExitCodes.Timeout, result.ExitCode);
            // No stall assertion — stall timeout is much longer than wall-clock, so it should not fire.
        }

        // ---- Process fails fast (non-zero exit) — not a stall ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task QuickFailureIsNotStall()
        {
            // A process that fails quickly with a non-zero exit code.
            // This is NOT a stall — it's a quick failure. Stall detection should not interfere.
            var info = ToProcessInfo(ToProcess(Operation.Fail()));
            info.Timeout = TimeSpan.FromSeconds(30);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(3);

            SandboxedProcessResult result = await RunProcess(info);

            XAssert.AreNotEqual(0, result.ExitCode, "Process should have failed");
            // No stall assertion — process exits too fast for stall timer to fire.
        }

        // ---- FirstReportActivityTimeout gives grace period for initialization ----

        [FactIfSupported(requiresWindowsBasedOperatingSystem: true)]
        public async Task FirstReportActivityTimeoutGivesGracePeriod()
        {
            // A process that sleeps briefly (simulating slow init) before doing file I/O.
            // With a short ReportActivityTimeout but a longer FirstReportActivityTimeout,
            // the process should NOT be killed during the initial sleep.
            // Once the first report arrives (from the WriteFile), the timer switches to ReportActivityTimeout.
            var outputFile = CreateOutputFileArtifact();
            var info = ToProcessInfo(
                ToProcess(
                    Operation.Sleep(2000),  // 2s sleep before any file IO
                    Operation.WriteFile(outputFile, "after init"),
                    Operation.ReadFile(outputFile)));
            info.Timeout = TimeSpan.FromSeconds(30);
            info.ReportActivityTimeout = TimeSpan.FromSeconds(5);
            info.FirstReportActivityTimeout = TimeSpan.FromSeconds(15);

            SandboxedProcessResult result = await RunProcess(info);

            // The sleep is within the first-report window, so the process should survive
            // and complete normally after the sleep.
            XAssert.AreEqual(0, result.ExitCode, "Process should have exited successfully");
            // No stall assertion — the sleep is within the first-report window.
        }

        #endregion
    }

    internal class RelaxedReportedFileAccessComparer : EqualityComparer<ReportedFileAccess>
    {
        private readonly PathTable m_pathTable;

        internal RelaxedReportedFileAccessComparer(PathTable pathTable)
        {
            m_pathTable = pathTable;
        }

        public override bool Equals(ReportedFileAccess x, ReportedFileAccess y)
        {
            return RelevantFieldsToString(x).Equals(RelevantFieldsToString(y));
        }

        public override int GetHashCode(ReportedFileAccess obj)
        {
            return RelevantFieldsToString(obj).GetHashCode();
        }

        private string RelevantFieldsToString(ReportedFileAccess rfa)
        {
            return I($"{rfa.GetPath(m_pathTable)}|{rfa.Status}|{rfa.RequestedAccess}|{rfa.ExplicitlyReported}");
        }
    }
}
