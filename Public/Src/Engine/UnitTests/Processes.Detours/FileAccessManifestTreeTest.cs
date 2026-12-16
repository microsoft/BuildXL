// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#if !FEATURE_SAFE_PROCESS_HANDLE
using SafeProcessHandle = BuildXL.Interop.Windows.SafeProcessHandle;
#endif
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Native.IO;
using BuildXL.Native.Processes;
using BuildXL.Native.Processes.Windows;
using BuildXL.Processes;
using BuildXL.Utilities.Core;
using Microsoft.Win32.SafeHandles;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes.Detours
{
    [TestClassIfSupported(requiresWindowsBasedOperatingSystem: true)]
    public class FileAccessManifestTreeTest : XunitBuildXLTest
    {
        /// <inheritdoc />
        public FileAccessManifestTreeTest(ITestOutputHelper output)
            : base(output)
        {
            // Debugger.Launch(); // uncomment this line to enable native debugging
        }

        [Fact]
        public void WritesThreeArchitectureDllPaths()
        {
            const string DllX86 = "manifest-dll-x86";
            const string DllX64 = "manifest-dll-x64";
            const string DllArm64 = "manifest-dll-arm64";

            var manifest = new FileAccessManifest(new PathTable());
            var setup = new FileAccessSetup
            {
                ReportPath = "#1",
                DllNameX86 = DllX86,
                DllNameX64 = DllX64,
                DllNameArm64 = DllArm64,
            };

            using var stream = new MemoryStream();
            bool debugFlagsMatch = false;
            ArraySegment<byte> payload = manifest.GetPayloadBytes(
                LoggingContext,
                setup,
                stream,
                timeoutMins: 1,
                ref debugFlagsMatch);
            string payloadText = Encoding.ASCII.GetString(
                payload.Array,
                payload.Offset,
                payload.Count);
            XAssert.Contains(payloadText, DllX86, DllX64, DllArm64);
        }

        [Fact]
        public void SelectsBinaryPathsPerWindowsDetoursGeneration()
        {
            string directory = AppContext.BaseDirectory;
            XAssert.IsTrue(
                File.Exists(Path.Combine(directory, @"ARM64\DetoursServices2.dll")),
                "The public ARM64 payload must be present while the fork remains the default.");

            var defaultPaths = new BinaryPaths(SandboxKind.Default);
            var publicPaths = new BinaryPaths(SandboxKind.WinDetours2);
            var forkPaths = new BinaryPaths(SandboxKind.WinDetours);

            foreach (BinaryPaths paths in new[] { defaultPaths, forkPaths })
            {
                XAssert.AreEqual(Path.Combine(directory, @"X64\BuildXLNatives.dll"), paths.NativeBridgePath);
                XAssert.AreEqual(Path.Combine(directory, @"X86\DetoursServices.dll"), paths.DllNameX86);
                XAssert.AreEqual(Path.Combine(directory, @"X64\DetoursServices.dll"), paths.DllNameX64);
                XAssert.AreEqual(string.Empty, paths.DllNameArm64);
                XAssert.AreEqual(string.Empty, paths.DllDirectoryArm64);
            }

            XAssert.AreEqual(Path.Combine(directory, @"X64\BuildXLNatives2.dll"), publicPaths.NativeBridgePath);
            XAssert.AreEqual(Path.Combine(directory, @"X86\DetoursServices2.dll"), publicPaths.DllNameX86);
            XAssert.AreEqual(Path.Combine(directory, @"X64\DetoursServices2.dll"), publicPaths.DllNameX64);
            XAssert.AreEqual(Path.Combine(directory, @"ARM64\DetoursServices2.dll"), publicPaths.DllNameArm64);
            XAssert.AreEqual(Path.Combine(directory, "ARM64"), publicPaths.DllDirectoryArm64);
        }

        [Fact]
        public async Task CachesBinaryPathsPerWindowsDetoursGeneration()
        {
            using var start = new Barrier(2);
            Task<BinaryPaths> defaultSelection = Task.Run(() =>
            {
                start.SignalAndWait();
                return BinaryPaths.GetForSandboxKind(SandboxKind.Default);
            });
            Task<BinaryPaths> publicSelection = Task.Run(() =>
            {
                start.SignalAndWait();
                return BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours2);
            });
            BinaryPaths[] paths = await Task.WhenAll(defaultSelection, publicSelection);

            XAssert.IsFalse(ReferenceEquals(paths[0], paths[1]));
            XAssert.IsTrue(ReferenceEquals(paths[0], BinaryPaths.GetForSandboxKind(SandboxKind.Default)));
            XAssert.IsTrue(ReferenceEquals(paths[1], BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours2)));
            XAssert.IsTrue(ReferenceEquals(paths[0], BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours)));
            XAssert.AreEqual(Path.Combine(AppContext.BaseDirectory, @"X64\BuildXLNatives.dll"), paths[0].NativeBridgePath);
            XAssert.AreEqual(Path.Combine(AppContext.BaseDirectory, @"X64\BuildXLNatives2.dll"), paths[1].NativeBridgePath);
            XAssert.AreEqual(string.Empty, paths[0].DllNameArm64);
            XAssert.AreEqual(Path.Combine(AppContext.BaseDirectory, @"ARM64\DetoursServices2.dll"), paths[1].DllNameArm64);
        }

        [Fact]
        public async Task SelectsNativeBindingsPerWindowsDetoursGeneration()
        {
            using var start = new Barrier(2);
            Task<IDetouredProcessNativeMethods> defaultSelection = Task.Run<IDetouredProcessNativeMethods>(() =>
            {
                start.SignalAndWait();
                return DetouredProcessNativeMethods.GetForSandboxKind(SandboxKind.Default);
            });
            Task<IDetouredProcessNativeMethods> publicSelection = Task.Run<IDetouredProcessNativeMethods>(() =>
            {
                start.SignalAndWait();
                return DetouredProcessNativeMethods.GetForSandboxKind(SandboxKind.WinDetours2);
            });
            IDetouredProcessNativeMethods[] bindings = await Task.WhenAll(defaultSelection, publicSelection);

            XAssert.IsFalse(ReferenceEquals(bindings[0], bindings[1]));
            XAssert.IsTrue(ReferenceEquals(bindings[0], DetouredProcessNativeMethods.WinDetours));
            XAssert.IsTrue(ReferenceEquals(bindings[0], DetouredProcessNativeMethods.GetForSandboxKind(SandboxKind.Default)));
            XAssert.IsTrue(ReferenceEquals(bindings[0], DetouredProcessNativeMethods.GetForSandboxKind(SandboxKind.WinDetours)));
            XAssert.IsTrue(ReferenceEquals(bindings[1], DetouredProcessNativeMethods.GetForSandboxKind(SandboxKind.WinDetours2)));
        }

        [Fact]
        public void InjectorConstructionRetainsSelectedNativeBinding()
        {
            var bindingField = typeof(ProcessInjectorWin).GetField("m_nativeMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            XAssert.IsNotNull(bindingField);
            using var invalidHandle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            BinaryPaths forkPaths = BinaryPaths.GetForSandboxKind(SandboxKind.Default);

            using var defaultOwner = new ProcessInjectorWin(
                Guid.NewGuid(),
                invalidHandle,
                invalidHandle,
                forkPaths.DllNameX86,
                forkPaths.DllNameX64,
                forkPaths.DllNameArm64,
                payload: default);
            XAssert.IsFalse(defaultOwner.IsDisposed);
            XAssert.IsTrue(ReferenceEquals(DetouredProcessNativeMethods.WinDetours, bindingField.GetValue(defaultOwner)));

            BinaryPaths publicPaths = BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours2);
            using var publicOwner = new ProcessInjectorWin(
                SandboxKind.WinDetours2,
                Guid.NewGuid(),
                invalidHandle,
                invalidHandle,
                publicPaths.DllNameX86,
                publicPaths.DllNameX64,
                publicPaths.DllNameArm64,
                payload: default);
            XAssert.IsFalse(publicOwner.IsDisposed);
            XAssert.IsTrue(ReferenceEquals(DetouredProcessNativeMethods.WinDetours2, bindingField.GetValue(publicOwner)));

            using var forkOwner = new ProcessInjectorWin(
                SandboxKind.WinDetours,
                Guid.NewGuid(),
                invalidHandle,
                invalidHandle,
                forkPaths.DllNameX86,
                forkPaths.DllNameX64,
                forkPaths.DllNameArm64,
                payload: default);
            XAssert.IsFalse(forkOwner.IsDisposed);
            XAssert.IsTrue(ReferenceEquals(DetouredProcessNativeMethods.WinDetours, bindingField.GetValue(forkOwner)));
        }

        [Fact]
        public void ProcessConstructionRetainsSelectedBinaryPaths()
        {
            var pathsField = typeof(SandboxedProcess)
                .GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic)
                .Single(field => field.FieldType == typeof(BinaryPaths));
            var info = new SandboxedProcessInfo(
                new PathTable(),
                fileStorage: null,
                fileName: CmdHelper.CmdX64,
                disableConHostSharing: false,
                loggingContext: LoggingContext)
            {
                SandboxKind = SandboxKind.Default,
                PipDescription = nameof(ProcessConstructionRetainsSelectedBinaryPaths),
            };

            using var defaultProcess = new SandboxedProcess(info);
            info.SandboxKind = SandboxKind.WinDetours2;
            using var publicProcess = new SandboxedProcess(info);
            info.SandboxKind = SandboxKind.WinDetours;
            using var forkProcess = new SandboxedProcess(info);

            XAssert.IsTrue(ReferenceEquals(
                BinaryPaths.GetForSandboxKind(SandboxKind.Default),
                pathsField.GetValue(defaultProcess)));
            XAssert.IsTrue(ReferenceEquals(
                BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours2),
                pathsField.GetValue(publicProcess)));
            XAssert.IsTrue(ReferenceEquals(
                BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours),
                pathsField.GetValue(forkProcess)));
        }

        [Fact]
        public void ProcessTreeRetainsSelectedNativeBinding()
        {
            var bindingField = typeof(ProcessInjectorWin).GetField("m_nativeMethods", BindingFlags.Instance | BindingFlags.NonPublic);
            XAssert.IsNotNull(bindingField);
            using var invalidReportHandle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);

            foreach (SandboxKind sandboxKind in new[] { SandboxKind.Default, SandboxKind.WinDetours2, SandboxKind.WinDetours })
            {
                BinaryPaths paths = BinaryPaths.GetForSandboxKind(sandboxKind);
                using var tree = new ProcessTreeContext(
                    Guid.NewGuid(),
                    invalidReportHandle,
                    payload: default,
                    binaryPaths: paths,
                    numRetriesPipeReadOnCancel: 0,
                    debugReporter: null,
                    loggingContext: LoggingContext);

                XAssert.IsFalse(tree.Injector.IsDisposed);
                XAssert.IsTrue(ReferenceEquals(
                    DetouredProcessNativeMethods.GetForSandboxKind(sandboxKind),
                    bindingField.GetValue(tree.Injector)));
            }
        }

        [Fact]
        public void ProcessTreeFailureIdentifiesSelectedNativeBridge()
        {
            BinaryPaths paths = BinaryPaths.GetForSandboxKind(SandboxKind.WinDetours2);
            using var reportHandle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            ProcessTreeContext createTree() => new ProcessTreeContext(
                Guid.NewGuid(),
                reportHandle,
                payload: default,
                binaryPaths: paths,
                numRetriesPipeReadOnCancel: 0,
                debugReporter: null,
                loggingContext: LoggingContext);

            using (var tree = createTree())
            {
                XAssert.IsFalse(tree.Injector.IsDisposed);
            }

            reportHandle.Dispose();
            var exception = Assert.Throws<BuildXLException>(() =>
            {
                using var tree = createTree();
            });
            Assert.IsType<ObjectDisposedException>(exception.InnerException);
            Assert.Contains(nameof(SandboxKind.WinDetours2), exception.Message);
            Assert.Contains(paths.NativeBridgePath, exception.Message);
        }

        [Fact]
        public void RootCreationUsesInjectorOwner()
        {
            XAssert.IsTrue(typeof(IDetouredProcessInjector).IsAssignableFrom(typeof(ProcessInjectorWin)));

            using var standardInput = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            using var standardOutput = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            using var standardError = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            using var job = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            using var injector = new RootCreatingInjector(new SafeHandle[] { standardInput, standardOutput, standardError, job });

            CreateDetouredProcessStatus status = ProcessUtilities.CreateDetouredProcess(
                "owner-command /arg",
                17,
                new IntPtr(23),
                "owner-working-directory",
                standardInput,
                standardOutput,
                standardError,
                job,
                injector,
                out SafeProcessHandle process,
                out SafeThreadHandle thread,
                out int processId,
                out int errorCode);

            XAssert.AreEqual(1, injector.CreateCalls);
            XAssert.AreEqual(CreateDetouredProcessStatus.HandleInheritanceFailed, status);
            XAssert.AreEqual(12345, processId);
            XAssert.AreEqual(56789, errorCode);
            XAssert.IsNull(process);
            XAssert.IsNull(thread);
        }

        /// <summary>
        /// Root injector shapes reaching native root creation.
        /// </summary>
        public enum RootInjectorKind
        {
            /// <nodoc />
            None,

            /// <nodoc />
            Legacy,

            /// <nodoc />
            Owned,
        }

        [Theory]
        [InlineData(RootInjectorKind.None)]
        [InlineData(RootInjectorKind.Legacy)]
        [InlineData(RootInjectorKind.Owned)]
        public void RootCreationPreservesNativeFailure(RootInjectorKind injectorKind)
        {
            using var tempFiles = new TempFileStorage(canGetFileNames: true, rootPath: Path.GetTempPath());
            string workingDirectory = tempFiles.GetUniqueDirectory("root-owner-");
            string executable = tempFiles.GetFileName(workingDirectory, "missing.exe");
            XAssert.IsFalse(File.Exists(executable));

            using var invalidStandardHandle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            using var noJob = new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
            using IProcessInjector injector = CreateRootInjector(injectorKind, invalidStandardHandle);

            CreateDetouredProcessStatus status = ProcessUtilities.CreateDetouredProcess(
                $"\"{executable}\"",
                ProcessUtilities.CREATE_NO_WINDOW,
                IntPtr.Zero,
                workingDirectory,
                invalidStandardHandle,
                invalidStandardHandle,
                invalidStandardHandle,
                noJob,
                injector,
                out SafeProcessHandle process,
                out SafeThreadHandle thread,
                out int processId,
                out int errorCode);

            using var processHandle = process;
            using var threadHandle = thread;
            AssertMissingExecutableRootFailure(status, errorCode, processId, processHandle, threadHandle);
            if (injectorKind == RootInjectorKind.Legacy)
            {
                XAssert.AreEqual(1, ((LegacyRootInjector)injector).PointerRequests);
            }
        }

        private static IProcessInjector CreateRootInjector(RootInjectorKind injectorKind, SafeHandle invalidPipe)
        {
            switch (injectorKind)
            {
                case RootInjectorKind.None:
                    return null;
                case RootInjectorKind.Legacy:
                    return new LegacyRootInjector();
                case RootInjectorKind.Owned:
                    BinaryPaths paths = BinaryPaths.GetForSandboxKind(SandboxKind.Default);
                    IProcessInjector injector = ProcessUtilities.CreateProcessInjector(
                        Guid.NewGuid(),
                        invalidPipe,
                        invalidPipe,
                        paths.DllNameX86,
                        paths.DllNameX64,
                        paths.DllNameArm64,
                        payload: default);
                    XAssert.IsTrue(injector is ProcessInjectorWin);
                    XAssert.IsFalse(injector.IsDisposed);
                    return injector;
                default:
                    throw new ArgumentOutOfRangeException(nameof(injectorKind));
            }
        }
        [Fact]
        public void InjectorRetainsNativeBindingForItsLifetime()
        {
            using var invalidHandle = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
            var firstBinding = new RecordingInjectorNativeMethods(new IntPtr(123), nativeResult: 301);
            var secondBinding = new RecordingInjectorNativeMethods(new IntPtr(456), nativeResult: 601);
            var payload = new ArraySegment<byte>(new byte[] { 11, 22, 33, 44 }, 1, 2);
            using var firstOwner = new ProcessInjectorWin(
                firstBinding,
                Guid.NewGuid(),
                invalidHandle,
                invalidHandle,
                "binding-x86",
                "binding-x64",
                "binding-arm64",
                payload);
            using var secondOwner = new ProcessInjectorWin(
                secondBinding,
                Guid.NewGuid(),
                invalidHandle,
                invalidHandle,
                "binding-x86",
                "binding-x64",
                "binding-arm64",
                payload);

            foreach (var (owner, binding) in new[] { (firstOwner, firstBinding), (secondOwner, secondBinding) })
            {
                XAssert.IsFalse(owner.IsDisposed);
                XAssert.AreEqual((uint)binding.NativeResult, owner.Inject(17, inheritedHandles: false));
                CreateDetouredProcessStatus status = ProcessUtilities.CreateDetouredProcess(
                    "binding-command",
                    0,
                    IntPtr.Zero,
                    "binding-directory",
                    invalidHandle,
                    invalidHandle,
                    invalidHandle,
                    invalidHandle,
                    owner,
                    out SafeProcessHandle process,
                    out SafeThreadHandle thread,
                    out int processId,
                    out int errorCode);

                XAssert.AreEqual(CreateDetouredProcessStatus.HandleInheritanceFailed, status);
                XAssert.AreEqual(binding.NativeResult, errorCode);
                XAssert.AreEqual(binding.NativeResult + 1, processId);
                XAssert.IsNull(process);
                XAssert.IsNull(thread);
                owner.Dispose();
                owner.Dispose();
                XAssert.IsTrue(owner.IsDisposed);
                XAssert.ArrayEqual(new[] { "Create", "Inject", "Root", "Destroy" }, binding.Calls.ToArray());
            }
        }

        [Fact]
        public void PinnedPublicDeploymentIncludesArm64Payload()
        {
            var relativePaths = new[]
            {
                @"X64\BuildXLNatives.dll",
                @"X64\BuildXLNatives2.dll",
                @"X86\DetoursServices.dll",
                @"X86\DetoursServices2.dll",
                @"X64\DetoursServices.dll",
                @"X64\DetoursServices2.dll",
                @"ARM64\DetoursServices2.dll",
            };

            foreach (string relativePath in relativePaths)
            {
                string componentPath = Path.Combine(AppContext.BaseDirectory, relativePath);
                XAssert.IsTrue(
                    File.Exists(componentPath),
                    $"Windows deployment is missing native component: {componentPath}");

                string debugPath = Path.ChangeExtension(componentPath, ".pdb");
                XAssert.IsTrue(
                    File.Exists(debugPath),
                    $"Windows deployment is missing native debug symbols: {debugPath}");

                using (var stream = File.OpenRead(componentPath))
                using (var reader = new PEReader(stream))
                {
                    DebugDirectoryEntry codeView = reader.ReadDebugDirectory()
                        .Single(entry => entry.Type == DebugDirectoryEntryType.CodeView);
                    string linkedDebugPath = reader.ReadCodeViewDebugDirectoryData(codeView).Path;
                    XAssert.IsTrue(
                        string.Equals(Path.GetFileName(debugPath), Path.GetFileName(linkedDebugPath), StringComparison.OrdinalIgnoreCase),
                        $"Linked PDB '{linkedDebugPath}' must retain the deployed name '{debugPath}'.");
                }
            }
        }

        /// <summary>
        /// Exercise that the API can tolerate some edge cases: in this case,
        /// a manifest which contains nothing but the root node, and an empty path.
        /// </summary>
        [Fact]
        public void EmptyRecordEmptyPathManifestTest()
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt)
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            byte[] manifestTreeBytes = fam.GetManifestTreeBytes();

            uint conePolicyValue;
            uint nodePolicyValue;
            uint pathIdValue;
            Usn expectedUsn;

            bool success =
                global::BuildXL.Native.Processes.Windows.ProcessUtilitiesWin.FindFileAccessPolicyInTree(
                    manifestTreeBytes,
                    string.Empty,
                    new UIntPtr(0),
                    out conePolicyValue,
                    out nodePolicyValue,
                    out pathIdValue,
                    out expectedUsn);

            XAssert.IsTrue(success, "Unable to find path in manifest.");
            XAssert.AreEqual((uint)FileAccessPolicy.Deny, nodePolicyValue);
            XAssert.AreEqual((uint)FileAccessPolicy.Deny, conePolicyValue);
            XAssert.AreEqual((uint)0, pathIdValue);
            XAssert.AreEqual(ReportedFileAccess.NoUsn, expectedUsn);
        }

        [Fact]
        public void EmptyRecordSimplePathManifestTest()
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt)
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            byte[] manifestTreeBytes = fam.GetManifestTreeBytes();

            uint conePolicyValue;
            uint nodePolicyValue;
            uint pathIdValue;
            Usn expectedUsn;

            var path = @"C:\Windows\System32\cmd.exe";
            bool success =
                global::BuildXL.Native.Processes.Windows.ProcessUtilitiesWin.FindFileAccessPolicyInTree(
                    manifestTreeBytes,
                    path,
                    new UIntPtr((uint)path.Length),
                    out conePolicyValue,
                    out nodePolicyValue,
                    out pathIdValue,
                    out expectedUsn);

            XAssert.IsTrue(success, "Unable to find path in manifest.");
            XAssert.AreEqual((uint)FileAccessPolicy.Deny, nodePolicyValue);
            XAssert.AreEqual((uint)FileAccessPolicy.Deny, conePolicyValue);
            XAssert.AreEqual((uint)0, pathIdValue);
            XAssert.AreEqual(ReportedFileAccess.NoUsn, expectedUsn);
        }

        [Fact]
        public void TryFindManifestPathForUsesCaseInsensitiveFragments()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var scope = AbsolutePath.Create(pathTable, @"C:\repo\source");
            var path = AbsolutePath.Create(pathTable, @"C:\repo\source\hotFile.cs");

            manifest.AddScope(scope, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
            manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowWrite);

            // Finalize the tree as it is before reports call TryFindManifestPathFor.
            _ = manifest.GetManifestTreeBytes();

            AbsolutePath caseVariant = AbsolutePath.Create(pathTable, @"c:\REPO\SOURCE\HOTFILE.CS");
            XAssert.IsTrue(manifest.TryFindManifestPathFor(caseVariant, out AbsolutePath manifestPath, out FileAccessPolicy policy));
            XAssert.AreEqual(path, manifestPath);
            XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.AllowWrite, policy);

            AbsolutePath missUnderScope = AbsolutePath.Create(pathTable, @"C:\repo\source\missing.cs");
            XAssert.IsTrue(manifest.TryFindManifestPathFor(missUnderScope, out manifestPath, out policy));
            XAssert.AreEqual(scope, manifestPath);
            XAssert.AreEqual(FileAccessPolicy.AllowRead, policy);

            AbsolutePath missOutsideScope = AbsolutePath.Create(pathTable, @"E:\other\missing.cs");
            XAssert.IsFalse(manifest.TryFindManifestPathFor(missOutsideScope, out manifestPath, out policy));
            XAssert.AreEqual(AbsolutePath.Invalid, manifestPath);
            XAssert.AreEqual(FileAccessPolicy.Deny, policy);

            byte[] originalTreeBytes = manifest.GetManifestTreeBytes();
            string[] originalDescription = manifest.Describe().ToArray();
            using var stream = new MemoryStream();
            manifest.Serialize(stream);
            stream.Position = 0;
            var deserializedManifest = FileAccessManifest.Deserialize(stream);

            XAssert.IsTrue(originalTreeBytes.SequenceEqual(deserializedManifest.GetManifestTreeBytes()));
            XAssert.IsTrue(originalDescription.SequenceEqual(deserializedManifest.Describe()));
        }

        [Fact]
        public void AddPathsMatchesRepeatedAddPath()
        {
            var pathTable = new PathTable();
            var baseline = new FileAccessManifest(pathTable);
            var bulk = new FileAccessManifest(pathTable);
            var scope = AbsolutePath.Create(pathTable, @"C:\repo");
            var paths = new[]
            {
                AbsolutePath.Create(pathTable, @"C:\repo\src\projectA\obj\one.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\src\projectB\obj\two.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\src\projectA\obj\three.dll"),
                AbsolutePath.Create(pathTable, @"D:\other\four.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\src\projectA\obj\one.dll"),
            };

            baseline.AddScope(scope, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            bulk.AddScope(scope, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);

            foreach (AbsolutePath path in paths)
            {
                baseline.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            }

            bulk.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            XAssert.IsTrue(baseline.GetManifestTreeBytes().SequenceEqual(bulk.GetManifestTreeBytes()));
            XAssert.IsTrue(baseline.Describe().SequenceEqual(bulk.Describe()));
        }

        [Fact]
        public void BulkPathAdderCachesAncestorsWithoutRetainingLeaves()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var baseline = new FileAccessManifest(pathTable);
            var paths = Enumerable.Range(0, 100)
                .Select(i => AbsolutePath.Create(pathTable, $@"C:\repo\out\file{i}"))
                .ToArray();
            manifest.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            foreach (var path in paths)
            {
                baseline.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            }

            var state = typeof(FileAccessManifest).GetField(
                "m_compactBuilder",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(manifest);
            var cachedNodes = (System.Collections.IDictionary)state.GetType()
                .GetField("m_ancestors", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(state);
            XAssert.IsTrue(cachedNodes.Contains(paths[0].GetParent(pathTable)));
            XAssert.IsFalse(paths.Any(path => cachedNodes.Contains(path)));

            // A former leaf can subsequently be used as an ancestor, or receive another policy.
            var child = paths[0].Combine(pathTable, "child");
            manifest.AddPaths(new[] { child, paths[0] }, ~FileAccessPolicy.AllowWrite, FileAccessPolicy.AllowRead);
            baseline.AddPath(child, ~FileAccessPolicy.AllowWrite, FileAccessPolicy.AllowRead);
            baseline.AddPath(paths[0], ~FileAccessPolicy.AllowWrite, FileAccessPolicy.AllowRead);
            XAssert.IsTrue(cachedNodes.Contains(paths[0]));
            XAssert.IsFalse(cachedNodes.Contains(child));

            var root = AbsolutePath.Create(pathTable, @"D:\");
            manifest.AddPaths(new[] { root, root.Combine(pathTable, "child"), root }, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(root, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(root.Combine(pathTable, "child"), FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(root, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            XAssert.IsTrue(baseline.GetManifestTreeBytes().SequenceEqual(manifest.GetManifestTreeBytes()));
        }

        [Fact]
        public void BulkPathAdderStateIsReleasedAtSeal()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var paths = new[]
            {
                AbsolutePath.Create(pathTable, @"C:\repo\projectA\one.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\projectB\two.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\projectA\three.dll"),
            };
            manifest.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            var stateField = typeof(FileAccessManifest).GetField(
                "m_compactBuilder",
                BindingFlags.Instance | BindingFlags.NonPublic);
            XAssert.IsNotNull(stateField);
            XAssert.IsNotNull(stateField.GetValue(manifest));

            byte[] expected = manifest.GetManifestTreeBytes();
            XAssert.AreEqual(expected.Length, manifest.MutableManifestSerializedSize);
            XAssert.AreEqual(manifest.Describe().Count(), manifest.MutableManifestNodeCount);

            using var stream = new MemoryStream();
            manifest.Serialize(stream);

            XAssert.IsTrue(manifest.IsManifestTreeBlockSealed);
            XAssert.IsNull(stateField.GetValue(manifest));
            XAssert.IsTrue(expected.SequenceEqual(manifest.GetManifestTreeBytes()));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(42)]
        public void MixedInsertionsPreservePoliciesAcrossSealing(int seed)
        {
            var pathTable = new PathTable();
            var compact = new FileAccessManifest(pathTable);
            var random = new Random(seed);
            var paths = new AbsolutePath[2048];
            for (int i = 0; i < paths.Length; i++)
            {
                string root = i % 3 == 0 ? @"\\server\share" : i % 3 == 1 ? @"C:\repo" : @"D:\repo";
                paths[i] = AbsolutePath.Create(pathTable, Path.Combine(root, "source", $"p{i % 17}", "\u0100\u65E5\u672C", $"file{i}.dll"));
            }

            compact.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);
            var directory = AbsolutePath.Create(pathTable, @"C:\repo\source");
            compact.AddPaths(new[] { directory }, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            for (int i = 0; i < paths.Length; i++)
            {
                int swapIndex = random.Next(i + 1);
                (paths[i], paths[swapIndex]) = (paths[swapIndex], paths[i]);
            }

            compact.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowWrite);
            for (int i = 0; i < 1024; i++)
            {
                AbsolutePath path = paths[random.Next(paths.Length)];
                AbsolutePath caseVariant = AbsolutePath.Create(pathTable, path.ToString(pathTable).ToUpperInvariant());
                switch (i % 3)
                {
                    case 0:
                        compact.AddScope(path.GetParent(pathTable), ~FileAccessPolicy.AllowWrite, FileAccessPolicy.AllowRead);
                        break;
                    case 1:
                        compact.AddPath(caseVariant, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
                        break;
                    default:
                        compact.AddPaths(new[] { caseVariant, path, directory }, ~FileAccessPolicy.AllowRead, FileAccessPolicy.AllowWrite);
                        break;
                }
            }

            var usnPath = AbsolutePath.Create(pathTable, @"C:\repo\source\usn.dll");
            compact.AddPath(usnPath, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead, new Usn(1234));
            compact.AddPath(usnPath, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess, new Usn(1234));
            string deepPath = @"C:\deep";
            for (int i = 0; i < 128; i++)
            {
                deepPath = Path.Combine(deepPath, $"d{i}");
            }

            compact.AddPath(AbsolutePath.Create(pathTable, deepPath), FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);

            byte[] expected = compact.GetManifestTreeBytes();
            XAssert.AreEqual(expected.Length, compact.MutableManifestSerializedSize);
            string[] expectedDescription = compact.Describe().ToArray();
            XAssert.AreEqual(compact.MutableManifestNodeCount, expectedDescription.Length);

            var queries = paths.Take(128).Concat(new[]
            {
                usnPath,
                AbsolutePath.Create(pathTable, @"C:\repo\source\missing.dll"),
                AbsolutePath.Create(pathTable, @"E:\missing.dll"),
            }).ToArray();
            var lookups = queries.Select(query =>
            {
                bool found = compact.TryFindManifestPathFor(query, out AbsolutePath path, out FileAccessPolicy policy);
                return (found, path, policy);
            }).ToArray();
            using var compactStream = new MemoryStream();
            compact.Serialize(compactStream);
            XAssert.IsTrue(expectedDescription.SequenceEqual(compact.Describe()));

            compactStream.Position = 0;
            var deserialized = FileAccessManifest.Deserialize(compactStream);
            XAssert.IsTrue(expected.SequenceEqual(deserialized.GetManifestTreeBytes()));
            XAssert.IsTrue(expectedDescription.SequenceEqual(deserialized.Describe()));
            foreach (var manifest in new[] { compact, deserialized })
            {
                for (int i = 0; i < queries.Length; i++)
                {
                    AbsolutePath query = AbsolutePath.Create(manifest.PathTable, queries[i].ToString(pathTable));
                    XAssert.AreEqual(lookups[i].found, manifest.TryFindManifestPathFor(query, out AbsolutePath actualPath, out FileAccessPolicy actualPolicy));
                    XAssert.AreEqual(lookups[i].path, actualPath);
                    XAssert.AreEqual(lookups[i].policy, actualPolicy);
                }
            }
        }

        [Fact]
        public void AddPathsMatchesInterleavedFileAndDirectoryPolicies()
        {
            var pathTable = new PathTable();
            var baseline = new FileAccessManifest(pathTable);
            var bulk = new FileAccessManifest(pathTable);
            var files = new[]
            {
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectA\obj\one.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectA\obj\two.dll"),
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectB\obj\three.dll"),
            };
            var directories = new[]
            {
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectA\obj"),
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectA"),
                AbsolutePath.Create(pathTable, @"C:\repo\out"),
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectB\obj"),
                AbsolutePath.Create(pathTable, @"C:\repo\out\projectB"),
            };

            baseline.AddPath(files[0], FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(directories[0], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            baseline.AddPath(directories[1], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            baseline.AddPath(directories[2], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            baseline.AddPath(files[1], FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(files[2], FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            baseline.AddPath(directories[3], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
            baseline.AddPath(directories[4], FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);

            bulk.AddPaths(files, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            bulk.AddPaths(directories, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);

            XAssert.IsTrue(baseline.GetManifestTreeBytes().SequenceEqual(bulk.GetManifestTreeBytes()));
            XAssert.IsTrue(baseline.Describe().SequenceEqual(bulk.Describe()));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(7)]
        [InlineData(128)]
        public void MutableSizeMatchesSerializedTree(int pathCount)
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);

            for (int i = 0; i < pathCount; i++)
            {
                var path = AbsolutePath.Create(pathTable, $@"C:\repo\prójéct{i}\日本語\obj\résumé{i}-Журнал.dll");
                manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            }

            byte[] expected = manifest.GetManifestTreeBytes();
            XAssert.AreEqual(expected.Length, manifest.MutableManifestSerializedSize);
            XAssert.AreEqual(manifest.Describe().Count(), manifest.MutableManifestNodeCount);

            using var stream = new MemoryStream();
            manifest.Serialize(stream);

            byte[] actual = manifest.GetManifestTreeBytes();
            XAssert.AreEqual(expected.Length, actual.Length);
            XAssert.IsTrue(expected.SequenceEqual(actual));
        }

#if NETCOREAPP
        [Fact]
        public void PackedFragmentBlocksAreReleased()
        {
            var pathTable = new PathTable();
            var packed = new FileAccessManifest(pathTable);
            var paths = Enumerable.Range(0, 2048)
                .Select(i => AbsolutePath.Create(pathTable, $@"C:\repo\p{i % 7}\{i}-{new string('a', i % 29 + 1)}-" + "\u0100\u65E5\u672C"))
                .ToList();
            // Exercise growth boundaries, a full maximum-size block, and an oversized standalone fragment.
            foreach (int length in new[] { 510, 511, 512, 1023, 16383, 16384, 17000 })
            {
                paths.Insert(paths.Count / 2, AbsolutePath.Create(pathTable, @"C:\repo\" + new string('b', length)));
            }

            packed.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);
            packed.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);

            byte[] expected = packed.GetManifestTreeBytes();
            XAssert.AreEqual(expected.Length, packed.MutableManifestSerializedSize);
            WeakReference[] blocks = CaptureFragmentBuffers(packed);
            XAssert.IsTrue(blocks.Length > 1);
            XAssert.IsTrue(blocks.Length < packed.NormalizedFragmentCount / 2);

            using var packedStream = new MemoryStream();
            packed.Serialize(packedStream);
            XAssert.IsTrue(expected.SequenceEqual(packed.GetManifestTreeBytes()));
            XAssert.IsFalse(packed.IsNormalizedFragmentCacheAllocated);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            XAssert.IsFalse(blocks.Any(block => block.IsAlive), "Sealing retained a fragment block.");
            GC.KeepAlive(packed);

            foreach (AbsolutePath path in paths.Where((_, index) => index % 127 == 0))
            {
                XAssert.IsTrue(packed.TryFindManifestPathFor(path, out AbsolutePath actualPath, out FileAccessPolicy actualPolicy));
                XAssert.AreEqual(path, actualPath);
                XAssert.AreEqual(FileAccessPolicy.AllowReadIfNonexistent | FileAccessPolicy.AllowRead, actualPolicy);
            }

            packedStream.Position = 0;
            XAssert.IsTrue(expected.SequenceEqual(FileAccessManifest.Deserialize(packedStream).GetManifestTreeBytes()));
        }

        // Keep strong references to the backing blocks out of the frame that checks their collection.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] CaptureFragmentBuffers(FileAccessManifest manifest)
        {
            var cache = (System.Collections.IDictionary)typeof(FileAccessManifest)
                .GetField("m_normalizedFragments", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(manifest);
            var blocks = new HashSet<byte[]>();
            foreach (object fragment in cache.Values)
            {
                blocks.Add((byte[])fragment.GetType().GetField("Bytes").GetValue(fragment));
            }

            return blocks.Select(block => new WeakReference(block)).ToArray();
        }

#endif

        [Theory]
        [InlineData(0, 0)]
        [InlineData(3, 1)]
        [InlineData(17, 7)]
        [InlineData(64, 1024)]
        public void DirectSerializationPreservesPayloadHeader(int headerLength, int pathCount)
        {
            var pathTable = new PathTable();
            var direct = new FileAccessManifest(pathTable);
            direct.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);
            for (int i = 0; i < pathCount; i++)
            {
                string name = new string('a', i % 3 + 1) + $"-{i}-\u0100\u65E5\u672C";
                direct.AddPath(
                    AbsolutePath.Create(pathTable, Path.Combine(@"C:\repo", name)),
                    FileAccessPolicy.MaskNothing,
                    FileAccessPolicy.AllowRead,
                    new Usn((ulong)i + 1));
            }

            byte[] expectedTree = direct.GetManifestTreeBytes();
            byte[] sourceHeader = Enumerable.Range(0, headerLength + 10).Select(i => unchecked((byte)(i * 17 + 1))).ToArray();
            var header = new ArraySegment<byte>(sourceHeader, 5, headerLength);
            var seal = (Action<FileAccessManifest, ArraySegment<byte>>)typeof(FileAccessManifest)
                .GetMethod("SealManifestTree", BindingFlags.Instance | BindingFlags.NonPublic)
                .CreateDelegate(typeof(Action<FileAccessManifest, ArraySegment<byte>>));
            seal(direct, header);

            var treeField = typeof(FileAccessManifest).GetField("m_sealedManifestTreeBlock", BindingFlags.Instance | BindingFlags.NonPublic);
            var actualBlock = (byte[])treeField.GetValue(direct);
            XAssert.IsTrue(header.SequenceEqual(actualBlock.Take(headerLength)));
            XAssert.AreEqual(headerLength + expectedTree.Length, actualBlock.Length);
            XAssert.IsTrue(expectedTree.SequenceEqual(direct.GetManifestTreeBytes()));
            XAssert.IsTrue(direct.IsFinalized);

            using var stream = new MemoryStream();
            direct.Serialize(stream);
            stream.Position = 0;
            XAssert.IsTrue(expectedTree.SequenceEqual(FileAccessManifest.Deserialize(stream).GetManifestTreeBytes()));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(128)]
        public void PayloadSharesOwnedTreeBufferAndPreservesSerialization(int pathCount)
        {
            var pathTable = new PathTable();
            var manifest = createManifest();
            var presealed = createManifest();
            byte[] expectedTree = manifest.GetManifestTreeBytes();
            string[] expectedDescription = manifest.Describe().ToArray();

            using var expectedSerialization = new MemoryStream();
            presealed.Serialize(expectedSerialization);
            using var expectedScratch = new MemoryStream();
            using var scratch = new MemoryStream();
            ArraySegment<byte> expectedPayload = GetPayload(presealed, expectedScratch);
            ArraySegment<byte> payload = GetPayload(manifest, scratch);
            XAssert.IsTrue(expectedPayload.SequenceEqual(payload));

            var treeField = typeof(FileAccessManifest).GetField("m_sealedManifestTreeBlock", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.Same(payload.Array, treeField.GetValue(manifest));
            Assert.NotSame(scratch.GetBuffer(), payload.Array);
            byte[] firstPayload = payload.ToArray();

            Array.Clear(scratch.GetBuffer(), 0, scratch.Capacity);
            scratch.SetLength(payload.Count + 1024);
            XAssert.IsTrue(expectedTree.SequenceEqual(manifest.GetManifestTreeBytes()));
            XAssert.IsTrue(expectedDescription.SequenceEqual(manifest.Describe()));

            using var serialization = new MemoryStream();
            manifest.Serialize(serialization);
            XAssert.IsTrue(expectedSerialization.ToArray().SequenceEqual(serialization.ToArray()));
            serialization.Position = 0;
            var deserialized = FileAccessManifest.Deserialize(serialization);
            XAssert.IsTrue(expectedTree.SequenceEqual(deserialized.GetManifestTreeBytes()));
            using var deserializedScratch = new MemoryStream();
            XAssert.IsTrue(firstPayload.SequenceEqual(GetPayload(deserialized, deserializedScratch)));

            if (pathCount > 0)
            {
                var path = AbsolutePath.Create(pathTable, @"c:\REPO\SOURCE\PROJECT0\OUTPUT.DLL");
                var policy = FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess;
                XAssert.IsTrue(manifest.TryFindManifestPathFor(path, out AbsolutePath found, out FileAccessPolicy actualPolicy));
                XAssert.AreEqual(path, found);
                XAssert.AreEqual(policy, actualPolicy);
                XAssert.IsTrue(manifest.TryFindManifestPathForSealedTreeByFragmentForTesting(path, out found, out actualPolicy));
                XAssert.AreEqual(path, found);
                XAssert.AreEqual(policy, actualPolicy);
                manifest.CreateSealedPathIndexForTesting();
                XAssert.IsTrue(manifest.TryFindManifestPathForSealedTreeByIndexForTesting(path, out found, out actualPolicy));
                XAssert.AreEqual(path, found);
                XAssert.AreEqual(policy, actualPolicy);
                var deserializedPath = AbsolutePath.Create(deserialized.PathTable, path.ToString(pathTable));
                XAssert.IsTrue(deserialized.TryFindManifestPathFor(deserializedPath, out found, out actualPolicy));
                XAssert.AreEqual(path, found);
                XAssert.AreEqual(policy, actualPolicy);
            }

            var missingPath = AbsolutePath.Create(pathTable, @"D:\unrelated\file");
            XAssert.IsFalse(manifest.TryFindManifestPathFor(missingPath, out _, out FileAccessPolicy missingPolicy));
            XAssert.AreEqual(FileAccessPolicy.Deny, missingPolicy);

            string longerReportPath = new string('r', 1024);
            expectedPayload = GetPayload(presealed, expectedScratch, longerReportPath);
            ArraySegment<byte> secondPayload = GetPayload(manifest, scratch, longerReportPath);
            XAssert.IsTrue(expectedPayload.SequenceEqual(secondPayload));
            XAssert.IsTrue(firstPayload.SequenceEqual(payload));
            scratch.Dispose();
            XAssert.IsTrue(expectedTree.SequenceEqual(manifest.GetManifestTreeBytes()));
            XAssert.IsTrue(expectedDescription.SequenceEqual(manifest.Describe()));

            FileAccessManifest createManifest()
            {
                var result = new FileAccessManifest(pathTable);
                if (pathCount > 0)
                {
                    result.AddScope(AbsolutePath.Create(pathTable, @"C:\repo\source"), FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
                }

                for (int i = 0; i < pathCount; i++)
                {
                    result.AddPath(
                        AbsolutePath.Create(pathTable, $@"C:\repo\source\project{i}\output.dll"),
                        FileAccessPolicy.MaskNothing,
                        FileAccessPolicy.ReportAccess);
                }

                return result;
            }
        }

#if NETCOREAPP
        [Fact]
        public void PayloadDoesNotAllocateASecondTreeSizedBuffer()
        {
            using var scratch = new MemoryStream(4096);
            _ = GetPayload(new FileAccessManifest(new PathTable()), scratch);
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            for (int i = 0; i < 4096; i++)
            {
                manifest.AddPath(
                    AbsolutePath.Create(pathTable, $@"C:\repo\long-output-file-name-to-make-serialized-records-dominate-scratch-space-{i}.dll"),
                    FileAccessPolicy.MaskNothing,
                    FileAccessPolicy.ReportAccess);
            }

            long treeSize = manifest.MutableManifestSerializedSize;
            long before = GC.GetAllocatedBytesForCurrentThread();
            ArraySegment<byte> payload = GetPayload(manifest, scratch);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            XAssert.IsTrue(
                allocated < treeSize * 3 / 2,
                $"Allocated {allocated} bytes for a {treeSize}-byte tree and {payload.Count}-byte payload.");
        }
#endif

        private ArraySegment<byte> GetPayload(FileAccessManifest manifest, MemoryStream scratch, string reportPath = "#123")
        {
            bool debugFlagsMatch = true;
            return manifest.GetPayloadBytes(
                LoggingContext,
                new FileAccessSetup { DllNameX64 = "detours64.dll", DllNameX86 = "detours32.dll", ReportPath = reportPath },
                scratch,
                timeoutMins: 10,
                ref debugFlagsMatch);
        }

        [Fact]
        public void SerializationScratchHandlesWideAndDeepTrees()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);

            for (int i = 0; i < 1_024; i++)
            {
                manifest.AddPath(
                    AbsolutePath.Create(pathTable, $@"C:\wide\child{i}.dll"),
                    FileAccessPolicy.MaskNothing,
                    FileAccessPolicy.ReportAccess);
            }

            string deepPath = @"C:\deep";
            for (int i = 0; i < 64; i++)
            {
                deepPath = Path.Combine(deepPath, $"d{i}");
            }

            manifest.AddPath(
                AbsolutePath.Create(pathTable, deepPath),
                FileAccessPolicy.MaskNothing,
                FileAccessPolicy.AllowRead);

            byte[] expected = manifest.GetManifestTreeBytes();
            using var stream = new MemoryStream();
            manifest.Serialize(stream);

            XAssert.AreEqual(expected.Length, manifest.MutableManifestSerializedSize);
            XAssert.IsTrue(expected.SequenceEqual(manifest.GetManifestTreeBytes()));
        }

        [Theory]
        [InlineData(@"C:\repo\source\日本語\obj\Журнал.dll", @"c:\REPO\SOURCE\日本語\OBJ\Журнал.DLL")]
        [InlineData(@"C:\repo\source\Ā\obj\output.dll", @"c:\REPO\SOURCE\Ā\OBJ\OUTPUT.DLL")]
        [InlineData(@"C:\repo\source\😀\obj\output.dll", @"c:\REPO\SOURCE\😀\OBJ\OUTPUT.DLL")]
        public void Utf16PathLookupMatchesAcrossSerialization(string pathValue, string caseVariantValue)
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var scope = AbsolutePath.Create(pathTable, @"C:\repo\source");
            var path = AbsolutePath.Create(pathTable, pathValue);
            var caseVariant = AbsolutePath.Create(pathTable, caseVariantValue);

            manifest.AddScope(scope, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
            manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            _ = manifest.GetManifestTreeBytes();

            XAssert.IsTrue(manifest.TryFindManifestPathFor(caseVariant, out AbsolutePath mutablePath, out FileAccessPolicy mutablePolicy));

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            XAssert.IsTrue(manifest.TryFindManifestPathFor(caseVariant, out AbsolutePath sealedPath, out FileAccessPolicy sealedPolicy));
            XAssert.AreEqual(mutablePath, sealedPath);
            XAssert.AreEqual(mutablePolicy, sealedPolicy);
            XAssert.AreEqual(path, sealedPath);
            XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess, sealedPolicy);
            // With a promotion threshold of 1, the sealed lookup above promotes the index immediately.
            XAssert.IsTrue(manifest.IsSealedPathIndexAllocated);
        }

        [Theory]
        [InlineData("MiXeD.dll", 1)]
        [InlineData("\u00E9\u00C0", 1)]
        [InlineData("\u0100\u65E5\u672C\uD83D\uDE00", 1)]
        [InlineData("a", 1023)]
        [InlineData("a", 1024)]
        [InlineData("\u0100", 4096)]
        [InlineData("\u0100", 40000)]
        public void ManifestFragmentNormalizationMatchesStringNormalization(string value, int repetitions)
        {
            string fragment = string.Concat(Enumerable.Repeat(value, repetitions));
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            StringId fragmentId = StringId.Create(pathTable.StringTable, fragment);
            var normalize = typeof(FileAccessManifest).GetMethod("GetNormalizedFragment", BindingFlags.Instance | BindingFlags.NonPublic);
            XAssert.IsNotNull(normalize);
            object normalized = normalize.Invoke(manifest, new object[] { fragmentId });
            var normalizedType = normalized.GetType();
            var bytes = (byte[])normalizedType.GetField("Bytes").GetValue(normalized);
            int offset = (int)normalizedType.GetProperty("Offset").GetValue(normalized);
            int length = (int)normalizedType.GetProperty("Length").GetValue(normalized);
            int hashCode = (int)normalizedType.GetField("HashCode").GetValue(normalized);

            int expectedHashCode = global::BuildXL.Native.Processes.ProcessUtilities.NormalizeAndHashPath(fragment, out byte[] expectedBytes);
            XAssert.AreEqual(expectedHashCode, hashCode);
            XAssert.IsTrue(expectedBytes.SequenceEqual(bytes.Skip(offset).Take(length)));
        }

        [Fact]
        public void ManifestConstructionDoesNotAllocateExpandedFragmentStrings()
        {
#if NETCOREAPP
            string pathValue = @"C:\repo\" + new string('a', 512);
            long measureAllocation(bool warmStringCache)
            {
                var pathTable = new PathTable();
                var manifest = new FileAccessManifest(pathTable);
                AbsolutePath path = AbsolutePath.Create(pathTable, pathValue);
                if (warmStringCache)
                {
                    for (AbsolutePath current = path; current.IsValid; current = current.GetParent(pathTable))
                    {
                        _ = pathTable.StringTable.GetString(current.GetName(pathTable).StringId);
                    }
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowRead);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            // Warm both execution paths before comparing fresh manifests with cold and warm string caches.
            _ = measureAllocation(false);
            _ = measureAllocation(true);
            long coldCacheBytes = measureAllocation(false);
            long warmCacheBytes = measureAllocation(true);
            XAssert.IsTrue(
                coldCacheBytes <= warmCacheBytes + 512,
                $"String cache misses added allocations: cold={coldCacheBytes}, warm={warmCacheBytes}.");
#endif
        }

        [Fact]
        public void SerializationReleasesMutableState()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var scope = AbsolutePath.Create(pathTable, @"C:\repo\source");
            var path = AbsolutePath.Create(pathTable, @"C:\repo\source\hotFile.cs");

            manifest.AddScope(scope, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
            manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowWrite);
            byte[] originalTreeBytes = manifest.GetManifestTreeBytes();

            XAssert.IsTrue(manifest.NormalizedFragmentCount > 0);

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            XAssert.IsTrue(manifest.IsManifestTreeBlockSealed);
            XAssert.IsFalse(manifest.IsManifestTreeHydrated);
            XAssert.IsFalse(manifest.IsNormalizedFragmentCacheAllocated);
            XAssert.IsFalse(manifest.IsSealedPathIndexAllocated);

            AbsolutePath caseVariant = AbsolutePath.Create(pathTable, @"c:\REPO\SOURCE\HOTFILE.CS");
            XAssert.IsTrue(manifest.TryFindManifestPathFor(caseVariant, out AbsolutePath manifestPath, out FileAccessPolicy policy));
            XAssert.AreEqual(path, manifestPath);
            XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.AllowWrite, policy);
            XAssert.IsTrue(originalTreeBytes.SequenceEqual(manifest.GetManifestTreeBytes()));
            XAssert.IsFalse(manifest.IsManifestTreeHydrated);
            XAssert.IsFalse(manifest.IsNormalizedFragmentCacheAllocated);
            // With a promotion threshold of 1, the lookup above promotes the index immediately.
            XAssert.IsTrue(manifest.IsSealedPathIndexAllocated);
        }

        [Fact]
        public void SealedTreeLookupMatchesMutableTreeLookup()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var root = AbsolutePath.Create(pathTable, @"C:\repo\source");
            manifest.AddScope(root, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);

            var queries = new List<AbsolutePath>();
            for (int i = 0; i < 128; i++)
            {
                AbsolutePath path = AbsolutePath.Create(pathTable, $@"C:\repo\source\project{i}\obj\output{i}.dll");
                manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
                queries.Add(path);
                queries.Add(AbsolutePath.Create(pathTable, $@"c:\REPO\SOURCE\PROJECT{i}\OBJ\OUTPUT{i}.DLL"));
                queries.Add(AbsolutePath.Create(pathTable, $@"C:\repo\source\project{i}\obj\missing{i}.dll"));
                queries.Add(AbsolutePath.Create(pathTable, $@"C:\repo\source\project{i}\obj\output{i}.dll\descendant"));
            }

            AbsolutePath unicodePath = AbsolutePath.Create(pathTable, @"C:\repo\source\prójéct\obj\résumé.dll");
            manifest.AddPath(unicodePath, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            queries.Add(unicodePath);
            queries.Add(AbsolutePath.Create(pathTable, @"c:\REPO\SOURCE\PRÓJÉCT\OBJ\RÉSUMÉ.DLL"));
            queries.Add(AbsolutePath.Create(pathTable, @"D:\outside\missing.dll"));
            _ = manifest.GetManifestTreeBytes();

            var expected = queries
                .Select(path =>
                {
                    bool found = manifest.TryFindManifestPathFor(path, out AbsolutePath manifestPath, out FileAccessPolicy policy);
                    return (found, manifestPath, policy);
                })
                .ToArray();

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            XAssert.IsFalse(manifest.IsSealedPathIndexAllocated);
            for (int i = 0; i < queries.Count; i++)
            {
                bool found = manifest.TryFindManifestPathFor(queries[i], out AbsolutePath manifestPath, out FileAccessPolicy policy);
                XAssert.AreEqual(expected[i].found, found);
                XAssert.AreEqual(expected[i].manifestPath, manifestPath);
                XAssert.AreEqual(expected[i].policy, policy);
            }

            XAssert.IsFalse(manifest.IsManifestTreeHydrated);
        }

        [Fact]
        public void SealedTreeLookupPromotesAfterThreshold()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            AbsolutePath scope = AbsolutePath.Create(pathTable, @"C:\repo\source");
            AbsolutePath path = AbsolutePath.Create(pathTable, @"C:\repo\source\project\obj\output.dll");
            manifest.AddScope(scope, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
            manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            long createdBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexCreatedCount);
            long promotedBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPromotionCount);
            long fallbackBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexFallbackLookupCount);
            long reached1Before = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached1Count);
            long smallIndexBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16384OrLessCount);

            for (int i = 1; i < FileAccessManifest.SealedPathIndexPromotionLookupThreshold; i++)
            {
                XAssert.IsTrue(manifest.TryFindManifestPathFor(path, out AbsolutePath manifestPath, out FileAccessPolicy policy));
                XAssert.AreEqual(path, manifestPath);
                XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess, policy);
            }

            XAssert.IsFalse(manifest.IsSealedPathIndexAllocated);
            XAssert.IsTrue(manifest.TryFindManifestPathFor(path, out AbsolutePath promotedPath, out FileAccessPolicy promotedPolicy));
            XAssert.AreEqual(path, promotedPath);
            XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess, promotedPolicy);
            XAssert.IsTrue(manifest.IsSealedPathIndexAllocated);
            XAssert.AreEqual(FileAccessManifest.SealedPathIndexPromotionLookupThreshold, manifest.SealedPathLookupCount);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexCreatedCount) >= createdBefore + 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPromotionCount) >= promotedBefore + 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexFallbackLookupCount)
                    >= fallbackBefore + FileAccessManifest.SealedPathIndexPromotionLookupThreshold - 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached1Count)
                    >= reached1Before + 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16384OrLessCount)
                    >= smallIndexBefore + 1);
        }

        [Fact]
        public void SealedLookupMilestonesIncludePostPromotionLookups()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            AbsolutePath path = AbsolutePath.Create(pathTable, @"C:\repo\source\project\obj\output.dll");
            manifest.AddPath(path, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);
            long sealedBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount);

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount)
                    >= sealedBefore + 1);

            long reached65536Before = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached65536Count);
            long reached262144Before = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached262144Count);

            for (int i = 0; i < 1 << 18; i++)
            {
                XAssert.IsTrue(manifest.TryFindManifestPathFor(path, out AbsolutePath manifestPath, out FileAccessPolicy policy));
                XAssert.AreEqual(path, manifestPath);
                XAssert.AreEqual(FileAccessPolicy.ReportAccess, policy);
            }

            XAssert.IsTrue(manifest.IsSealedPathIndexAllocated);
            XAssert.AreEqual(1 << 18, manifest.SealedPathLookupCount);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached65536Count)
                    >= reached65536Before + 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedLookupReached262144Count)
                    >= reached262144Before + 1);
        }

        [Theory]
        [InlineData(1 << 14, SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16384OrLessCount)]
        [InlineData((1 << 14) + 1, SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize16385To65536Count)]
        [InlineData((1 << 16) + 1, SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSize65537To262144Count)]
        [InlineData((1 << 18) + 1, SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexSizeGreaterThan262144Count)]
        public void SealedPathIndexSizeTelemetryUsesExclusiveBuckets(
            int pathCount,
            SandboxedProcessFactory.SandboxedProcessCounters expectedCounter)
        {
            XAssert.AreEqual(expectedCounter, FileAccessManifest.GetPathIndexSizeCounter(pathCount));
        }

        [Fact]
        public void ConcurrentSealedTreeLookupsCreateOneIndex()
        {
            var pathTable = new PathTable();
            var manifest = new FileAccessManifest(pathTable);
            var paths = Enumerable.Range(0, 128)
                .Select(i => AbsolutePath.Create(pathTable, $@"C:\repo\source\project{i}\obj\output{i}.dll"))
                .ToArray();
            manifest.AddPaths(paths, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            using (var stream = new MemoryStream())
            {
                manifest.Serialize(stream);
            }

            long createdBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexCreatedCount);
            long promotedBefore = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPromotionCount);
            int failures = 0;

            Parallel.For(
                0,
                FileAccessManifest.SealedPathIndexPromotionLookupThreshold * 2,
                i =>
                {
                    AbsolutePath expected = paths[i % paths.Length];
                    if (!manifest.TryFindManifestPathFor(expected, out AbsolutePath actual, out FileAccessPolicy policy)
                        || actual != expected
                        || policy != FileAccessPolicy.ReportAccess)
                    {
                        Interlocked.Increment(ref failures);
                    }
                });

            XAssert.AreEqual(0, failures);
            XAssert.IsTrue(manifest.IsSealedPathIndexAllocated);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexCreatedCount) >= createdBefore + 1);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestPathIndexPromotionCount) >= promotedBefore + 1);
        }

        [Fact]
        public void DeserializedSealedTreeNeverPromotesToThePathIdIndex()
        {
            var originalPathTable = new PathTable();
            var original = new FileAccessManifest(originalPathTable);
            AbsolutePath originalScope = AbsolutePath.Create(originalPathTable, @"C:\repo\source");
            AbsolutePath originalPath = AbsolutePath.Create(originalPathTable, @"C:\repo\source\prójéct\日本語\output.dll");
            original.AddScope(originalScope, FileAccessPolicy.Deny, FileAccessPolicy.AllowRead);
            original.AddPath(originalPath, FileAccessPolicy.MaskNothing, FileAccessPolicy.ReportAccess);

            using var stream = new MemoryStream();
            original.Serialize(stream);
            stream.Position = 0;
            long sealedBeforeDeserialize = SandboxedProcessFactory.Counters.GetCounterValue(
                SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount);
            FileAccessManifest deserialized = FileAccessManifest.Deserialize(stream);
            XAssert.IsTrue(
                SandboxedProcessFactory.Counters.GetCounterValue(
                    SandboxedProcessFactory.SandboxedProcessCounters.FileAccessManifestSealedCount)
                    >= sealedBeforeDeserialize + 1);

            // Mint unrelated paths first so that the deserialized path table hands out ids that do not line up with
            // the ids embedded in the serialized tree. This is what a real out-of-proc execution looks like.
            _ = AbsolutePath.Create(deserialized.PathTable, @"D:\unrelated\a\b\c\d");
            _ = AbsolutePath.Create(deserialized.PathTable, @"D:\unrelated\e\f\g\h");
            AbsolutePath deserializedPath = AbsolutePath.Create(
                deserialized.PathTable,
                @"C:\repo\source\prójéct\日本語\output.dll");
            XAssert.AreNotEqual(originalPath.Value.Value, deserializedPath.Value.Value);

            deserialized.CreateSealedPathIndexForTesting();

            // The embedded path ids belong to the serializing process, so the index must never be built. Promoting it
            // would silently resolve every lookup to the root policy and report declared inputs as undeclared.
            XAssert.IsFalse(deserialized.IsSealedPathIndexAllocated);
            XAssert.IsFalse(deserialized.IsManifestTreeHydrated);
            XAssert.IsTrue(deserialized.TryFindManifestPathFor(
                deserializedPath,
                out AbsolutePath manifestPath,
                out FileAccessPolicy policy));
            XAssert.AreEqual(originalPath.Value.Value, manifestPath.Value.Value);
            XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess, policy);

            // Repeated lookups must stay on the fragment walk no matter how many times the manifest is queried.
            for (int i = 0; i < 64; i++)
            {
                XAssert.IsTrue(deserialized.TryFindManifestPathFor(deserializedPath, out _, out FileAccessPolicy repeatPolicy));
                XAssert.AreEqual(FileAccessPolicy.AllowRead | FileAccessPolicy.ReportAccess, repeatPolicy);
            }

            XAssert.IsFalse(deserialized.IsSealedPathIndexAllocated);
        }

        [Fact(Skip = "This is a benchmark.")]
        public void BenchmarkFileAccessManifestChildren()
        {
            FileAccessManifestChildrenBenchmark.Run();
        }

        /// <summary>
        /// This test exercises the ability of the manifest to tolerate trailing
        /// backslashes for directory leaves.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestTrailingSeparatorsManifestTest(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);

            AbsolutePath windows = vac.AddScope(@"C:\Windows\", FileAccessPolicy.AllowAll);
            AbsolutePath sys32 = vac.AddScope(@"C:\Windows\System32\", FileAccessPolicy.AllowReadAlways);
            vac.AddScopeCheck(@"C:\Windows", windows, FileAccessPolicy.AllowAll);
            vac.AddScopeCheck(@"C:\Windows\", windows, FileAccessPolicy.AllowAll);
            vac.AddScopeCheck(@"C:\windows\", windows, FileAccessPolicy.AllowAll);
            vac.AddScopeCheck(@"C:\Windows\System32", sys32, FileAccessPolicy.AllowReadAlways);
            vac.AddScopeCheck(@"C:\Windows\System32\", sys32, FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        /// <summary>
        /// This test will exercise a simple manifest to locate the policies for
        /// completely disjoint paths and scopes. Also tests case-insensitive matching
        /// by using lower and upper case in paths to find. No paths added have trailing '\\'.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SimpleRecordManifestTest(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);

            AbsolutePath windows = vac.AddScope(@"c:\windows", FileAccessPolicy.Deny, FileAccessPolicy.AllowAll);
            AbsolutePath programFiles = vac.AddScope(@"c:\program files", FileAccessPolicy.AllowRead, FileAccessPolicy.AllowAll);
            vac.AddPath(@"c:\utils\foo.exe", FileAccessPolicy.ReportAccess);
            vac.AddScope(@"e:\dev\buildxl\out", FileAccessPolicy.AllowWrite, FileAccessPolicy.MaskNothing);

            vac.AddScopeCheck(
                @"c:\program files\microsoft visual studio 14.0\common7\packages\debugger\x64\msdia120.dll",
                programFiles,
                FileAccessPolicy.AllowRead);
            vac.AddScopeCheck(
                @"c:\program files\microsoft visual studio 14.0\common7\packages\debugger\x64",
                programFiles,
                FileAccessPolicy.AllowRead);
            vac.AddScopeCheck(
                @"c:\program files\microsoft visual studio 14.0\common7\packages\debugger\x64\",
                programFiles,
                FileAccessPolicy.AllowRead);
            vac.AddScopeCheck(
                @"C:\Windows\System32\cmd.exe",
                windows,
                FileAccessPolicy.Deny);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestLinkExeManifestExample(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);

            fam.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\BuildXL\RestrictedTemp", FileAccessPolicy.Deny);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\VsCommon\12.0\SQM", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\Windows\INetCache", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Windows\", FileAccessPolicy.AllowAll);

            vac.AddPath(@"C:\windows\Globalization\Sorting\sortdefault.nls", FileAccessPolicy.AllowReadAlways, expectedEffectivePolicy: FileAccessPolicy.AllowAll);
            vac.AddPath(@"C:\windows\System32\tzres.dll", FileAccessPolicy.AllowReadAlways, expectedEffectivePolicy: FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\CoreXtPkgs\VisualCpp.BuildXL.12.0.30110.1\bin\x64\1033\LinkUI.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\CoreXtPkgs\VisualCpp.BuildXL.12.0.30110.1\bin\x64\Link.exe", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\CoreXtPkgs\VisualCpp.BuildXL.12.0.30110.1\bin\x64\mspdbsrv.exe", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\cl\detours.obj", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\cl_0\creatwth.obj", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\cl_1\disasm.obj", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\cl_2\image.obj", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\cl_3\modules.obj", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-X64\Detours-lib\Link\Detours.lib", FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestStyleCopCmdExeManifestExample(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);
            fam.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);

            AbsolutePath windowsPath = vac.AddScope(@"C:\windows", FileAccessPolicy.AllowAll);

            // check case-sensitivity on leading paths in non-exact path matches (canonical paths don't account for this in scopes)
            vac.AddScopeCheck(@"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\mscoreei.dll", windowsPath, FileAccessPolicy.AllowAll);

            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\BuildXL\RestrictedTemp", FileAccessPolicy.Deny);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\Windows\INetCache", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\windows", FileAccessPolicy.AllowAll); // intentionally redundant, matches the order in the policy of the actual tool
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\StyleCop.BuildXL.4.7.48.0", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\External\StyleCop\Settings.StyleCop", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Processes-dll\StyleCopCmd\StyleCopErrors.xml", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\mscorlib.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\StyleCop.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\StyleCopCmd.exe", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\StyleCopCmd.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\System.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\System.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\StyleCopCmd-deployment\deployment\System.XML.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\ExitCodes.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\FileAccessManifest.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\FileAccessPolicy.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\FileAccessSetup.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\FileAccessStatus.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\AsyncStreamReader.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\BinaryPaths.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\DetouredProcess.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\NativeMethods.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\Pipes.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\SafeIOCompletionPortHandle.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\SafeNullHandle.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\SafeProcessHandle.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\SafeThreadHandle.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Internal\SafeWaitHandleFromSafeHandle.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\ISandboxedProcessFileStorage.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\JobObject.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\PipEnvironment.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\Properties\AssemblyInfo.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\ReportedFileAccess.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\ReportedProcess.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\ReportType.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcess.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessFile.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessInfo.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessOutput.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessOutputBuilder.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessPipExecutor.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessResult.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Processes\SandboxedProcessTimes.cs", FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestCscExeTestRunnerGenManifestExample(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);
            fam.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);

            vac.AddScope(@"C:\ProgramData\Microsoft\Crypto\RSA\MachineKeys", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\BuildXL\RestrictedTemp", FileAccessPolicy.Deny);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\Windows\INetCache", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\windows", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\mscorlib.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\1033\alinkui.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\1033\cscui.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\csc.exe", FileAccessPolicy.AllowReadAlways, expectedUsn: new Usn(123));
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\csc.exe.config", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\csc.rsp", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\MsBuild.12.0.21005.7\v12.0\bin\default.win32manifest", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\VisualStudio.UnitTest.12.0.0\Microsoft.VisualStudio.QualityTools.UnitTestFramework.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLRunnerGen-exe\ccrewrite\BuildXLRunnerGen.exe", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Utilities-dll\ccrewrite\BuildXL.Utilities.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\Test-BuildXLRunnerGen-dll\csc\Test.BuildXLRunnerGen.dll", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\Test-BuildXLRunnerGen-dll\csc\Test.BuildXLRunnerGen.pdb", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\Test-BuildXL-TestUtilities-dll\ccrewrite\Test.BuildXL.TestUtilities.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Support\BuildXL.DevKey.snk", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\EmitTests.cs", FileAccessPolicy.AllowReadAlways, expectedUsn: new Usn(456));
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\EmitTestsBase.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\ImplicitFlagRewriterTests.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\LeaderElectionVisitorTests.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\ParserTestBase.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\ParserTests.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\Properties\AssemblyInfo.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\Test.BuildXLRunnerGen\SymbolTableBuilderTests.cs", FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestGenManifestExample(bool serializeManifest)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt, CreateDirectoryTranslator())
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);
            fam.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskAll, FileAccessPolicy.AllowReadIfNonexistent);

            vac.AddScope(@"C:\ProgramData\Microsoft\NetFramework\BreadcrumbStore", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\BuildXL\RestrictedTemp", FileAccessPolicy.Deny);
            vac.AddScope(@"C:\Users\User\AppData\Local\Microsoft\Windows\INetCache", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\windows", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.BondRpc.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Client.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Configuration.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Interfaces.Bond.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Interfaces.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.ObjectStore.Client.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.ObjectStore.Schema.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Service.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Cache.Velocity.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Utils.Base.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Utils.Bond.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Utils.FileSystem.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\CloudBuild.Utils.Logging.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\log4net.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.ApplicationInsights.Telemetry.Services.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.ApplicationInsights.Telemetry.Web.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.ApplicationServer.Caching.Client.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.ApplicationServer.Caching.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.Bond.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.Bond.Interfaces.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.Bond.Rpc.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.Search.ObjectStore.Client.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.Search.TplExtensions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.WindowsFabric.Common.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\Microsoft.WindowsFabric.Data.Common.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\CloudBuild.1.0.16\Release\ObjectStore.BondClient.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\mscorlib.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.Runtime.Serialization.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Pkgs\DotNetFxRefAssemblies.4.5.1.1\System.XML.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Pips-dll\ccrewrite\BuildXL.Pips.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Storage-dll\ccrewrite\BuildXL.Storage.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddScope(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Utilities-dll\BuildXLGen\", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Utilities-dll\BuildXLGen\BuildXL.g.cs", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Utilities-dll\BuildXLGen\BuildXL.g.xsd", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Transformers-Shared-dll\ccrewrite\BuildXL.Transformers.Shared.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXL-Utilities-dll\ccrewrite\BuildXL.Utilities.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.ToolSupport.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.ToolSupport.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.Transformers.Shared.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.Transformers.Shared.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.Utilities.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXL.Utilities.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXLGen.exe", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXLGen.exe.config", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\BuildXLGen.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\Microsoft.CodeAnalysis.CSharp.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\Microsoft.CodeAnalysis.CSharp.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\Microsoft.CodeAnalysis.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\Microsoft.CodeAnalysis.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\mscorlib.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Collections.Concurrent.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Collections.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Collections.Immutable.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ComponentModel.Annotations.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ComponentModel.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ComponentModel.EventBasedAsync.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Core.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Diagnostics.Contracts.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Diagnostics.Debug.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Diagnostics.Tools.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Diagnostics.Tracing.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Dynamic.Runtime.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Globalization.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.IO.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Linq.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Linq.Expressions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Linq.Parallel.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Linq.Queryable.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Net.NetworkInformation.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Net.Primitives.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Net.Requests.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ObjectModel.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Emit.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Emit.ILGeneration.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Emit.Lightweight.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Extensions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Metadata.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Metadata.pdb", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Reflection.Primitives.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Resources.ResourceManager.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.Extensions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.InteropServices.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.InteropServices.WindowsRuntime.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.Numerics.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.Serialization.Json.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.Serialization.Primitives.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Runtime.Serialization.Xml.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Security.Principal.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ServiceModel.Duplex.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ServiceModel.Http.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ServiceModel.NetTcp.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ServiceModel.Primitives.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.ServiceModel.Security.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Text.Encoding.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Text.Encoding.Extensions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Text.RegularExpressions.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Threading.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Threading.Tasks.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Threading.Tasks.Parallel.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Threading.Timer.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.XML.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Xml.ReaderWriter.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Xml.XDocument.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\Out\Objects\Debug-AnyCpu\BuildXLGen-deployment\deployment\System.Xml.XmlSerializer.dll", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\CoreBuildXLList.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\CoreBuildXLMap.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Describer.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\BuildXLList`1.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\BuildXLList`2.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\BuildXLMapKeyValuePair.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\BuildXLMap`2.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\BuildXLMap`3.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\EnvironmentContext.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\EvaluationError.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\EvaluatorContext.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\GlobalSuppressions.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ICallable.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IIndexable.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IKeyedIndexable.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IMemberable.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IQualifierValue.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IReportableContext.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ITransformer.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ITransformerBuilder.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ITransformerContextData.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IValue.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\IValueBuilder.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\ContextInfo.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\EnumerationType.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\Env.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\Env.ValueData.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\LambdaClosure.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\LambdaDescriptor.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\LambdaDescriptorContext.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\LambdaException.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\ListOperation.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\LogicRegistrar.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\MemberDescriptor.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\MemberOccurrence.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\PrimitiveValueResolver.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\ReadOnlyBitArray.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\RegistrationAttribute.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\TransformerType.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\TypeData.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\ValueOperationType.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\ValueType.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\Visibility.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Logic\VisitationColor.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\MemberableBase.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Paths.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\PipBuilder.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ProcessOutputs.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Properties\AssemblyInfo.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\QualifierId.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\QualifierTable.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Registration.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\TransformerContext.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\TransformerException.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\UnqualifiedLazy.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\UnqualifiedValue.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\ValueBase.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\IClrConfig.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\IExecutableDeployment.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\IRuntimeEnvironment.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\ITemplateBase.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\IVersion.cs", FileAccessPolicy.AllowReadAlways);
            vac.AddPath(@"E:\dev\BuildXL\src\BuildXL.Transformers\Values\StaticDirectory.cs", FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        /// <summary>
        /// This test attempts to reproduce the access pattern in the test project
        /// which has 1 project and 100 C# files. (Access pattern made by csc.exe.)
        /// This is intended to be a stress test.
        /// </summary>
        private void TestSolutionMockupManifestTest(int numFiles, bool serializeManifest = false)
        {
            var pt = new PathTable();
            var fam =
                new FileAccessManifest(pt)
                {
                    FailUnexpectedFileAccesses = false,
                    IgnoreCodeCoverage = false,
                    ReportFileAccesses = false,
                    ReportUnexpectedFileAccesses = false,
                    MonitorChildProcesses = false
                };

            var vac = new ValidationDataCreator(fam, pt);

            fam.AddScope(AbsolutePath.Invalid, FileAccessPolicy.MaskNothing, FileAccessPolicy.AllowReadIfNonexistent);
            vac.AddScopeCheck(@"C:\", AbsolutePath.Create(pt, @"C:\"), FileAccessPolicy.AllowReadIfNonexistent);

            AbsolutePath binPath = vac.AddScope(@"C:\Program Files (x86)\MsBuild\14.0\bin", FileAccessPolicy.AllowAll);
            vac.AddScopeCheck(@"C:\Program Files (x86)\MsBuild\14.0\bin\", binPath, FileAccessPolicy.AllowAll);
            vac.AddScopeCheck(@"C:\Program Files (x86)\MsBuild\14.0\bin\1033\cscui.dll", binPath, FileAccessPolicy.AllowAll);

            vac.AddPath(@"C:\Program Files (x86)\MsBuild\14.0\bin\csc.exe", FileAccessPolicy.AllowReadAlways, expectedEffectivePolicy: FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Users\Default\AppData\Local\Microsoft\BuildXL\RestrictedTemp", FileAccessPolicy.Deny);
            vac.AddScope(@"C:\Users\Default\AppData\Local\Microsoft\Windows\INetCache", FileAccessPolicy.AllowAll);
            vac.AddScope(@"C:\Windows", FileAccessPolicy.AllowAll);

            vac.AddPath(@"E:\dev\BuildXL\TestSolution\Out\Objects\Debug-X64\Project0\csc\Project0.dll", FileAccessPolicy.AllowAll);
            vac.AddPath(@"E:\dev\BuildXL\TestSolution\Out\Objects\Debug-X64\Project0\csc\Project0.pdb", FileAccessPolicy.AllowAll);

            for (int i = 1; i <= numFiles; ++i)
            {
                vac.AddPath(
                    Path.Combine(@"E:\dev\BuildXL\TestSolution\Project0", string.Format("Class{0}.cs", i)),
                    FileAccessPolicy.AllowReadAlways);
            }

            vac.AddScope(@"E:\dev\BuildXL\TestSolution\Project0\Properties\AssemblyInfo.cs", FileAccessPolicy.AllowReadAlways);

            ValidationDataCreator.TestManifestRetrieval(vac.DataItems, fam, serializeManifest);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TestSolution100(bool serializeManifest)
        {
            TestSolutionMockupManifestTest(100, serializeManifest);
        }

        [Fact]
        public void TestSolution1000()
        {
            TestSolutionMockupManifestTest(1000);
        }

        [Fact]
        public void TestSolution5000()
        {
            TestSolutionMockupManifestTest(5000);
        }

        [Fact]
        public void TestSolution10000()
        {
            TestSolutionMockupManifestTest(10000);
        }

        private static void AssertMissingExecutableRootFailure(
            CreateDetouredProcessStatus status,
            int errorCode,
            int processId,
            SafeProcessHandle processHandle,
            SafeThreadHandle threadHandle)
        {
            XAssert.AreEqual(CreateDetouredProcessStatus.ProcessCreationFailed, status);
            XAssert.AreEqual(NativeIOConstants.ErrorFileNotFound, errorCode);
            XAssert.AreEqual(0, processId);
            XAssert.IsTrue(processHandle == null || processHandle.IsInvalid);
            XAssert.IsTrue(threadHandle == null || threadHandle.IsInvalid);
        }

        private DirectoryTranslator CreateDirectoryTranslator()
        {
            var translator = new DirectoryTranslator();
            translator.AddTranslation(@"E:\", @"C:\");
            translator.AddTranslation(@"D:\el\io", @"D:\sh\io");

            translator.Seal();
            return translator;
        }

        private sealed class LegacyRootInjector : IProcessInjector
        {
            public bool IsDisposed => false;

            public int PointerRequests { get; private set; }

            public IntPtr Injector()
            {
                PointerRequests++;
                return IntPtr.Zero;
            }

            public uint Inject(uint processId, bool inheritedHandles)
            {
                throw new InvalidOperationException("The legacy root probe must not inject a child.");
            }

            public void Dispose()
            {
            }
        }

        private sealed class RecordingInjectorNativeMethods : IDetouredProcessNativeMethods
        {
            private readonly IntPtr m_injector;

            public RecordingInjectorNativeMethods(IntPtr injector, int nativeResult)
            {
                m_injector = injector;
                NativeResult = nativeResult;
            }

            public int NativeResult { get; }

            public List<string> Calls { get; } = new();

            public IntPtr CreateInjector(
                ref Guid payloadGuid,
                SafeHandle remoteInjectorPipe,
                SafeHandle reportPipe,
                string dllX86,
                string dllX64,
                string dllArm64,
                int payloadSize,
                IntPtr payload)
            {
                Calls.Add("Create");
                XAssert.AreEqual("binding-x86", dllX86);
                XAssert.AreEqual("binding-x64", dllX64);
                XAssert.AreEqual("binding-arm64", dllArm64);
                XAssert.AreEqual(2, payloadSize);
                var bytes = new byte[payloadSize];
                Marshal.Copy(payload, bytes, 0, bytes.Length);
                XAssert.ArrayEqual(new byte[] { 22, 33 }, bytes);
                return m_injector;
            }

            public uint Inject(IntPtr injector, uint processId, bool inheritedHandles)
            {
                XAssert.AreEqual(m_injector, injector);
                XAssert.AreEqual((uint)17, processId);
                XAssert.IsFalse(inheritedHandles);
                Calls.Add("Inject");
                return (uint)NativeResult;
            }

            public CreateDetouredProcessStatus CreateDetouredProcess(
                string lpcwCommandLine,
                int dwCreationFlags,
                IntPtr lpEnvironment,
                string lpcwWorkingDirectory,
                SafeHandle hStdInput,
                SafeHandle hStdOutput,
                SafeHandle hStdError,
                SafeHandle hJob,
                IntPtr injector,
                out SafeProcessHandle phProcess,
                out SafeThreadHandle phThread,
                out int pdwProcessId,
                out int errorCode)
            {
                XAssert.AreEqual(m_injector, injector);
                Calls.Add("Root");
                phProcess = null;
                phThread = null;
                pdwProcessId = NativeResult + 1;
                errorCode = NativeResult;
                return CreateDetouredProcessStatus.HandleInheritanceFailed;
            }

            public void Destroy(IntPtr injector)
            {
                XAssert.AreEqual(m_injector, injector);
                Calls.Add("Destroy");
            }

            public bool ApplyDriveMappings(PathMapping[] mappings)
            {
                throw new InvalidOperationException("Injector forwarding must not apply drive mappings.");
            }
        }

        private sealed class RootCreatingInjector : IDetouredProcessInjector
        {
            private readonly IReadOnlyList<SafeHandle> m_expectedHandles;

            public RootCreatingInjector(IReadOnlyList<SafeHandle> expectedHandles)
            {
                m_expectedHandles = expectedHandles;
            }

            public bool IsDisposed => false;

            public int CreateCalls { get; private set; }

            public IntPtr Injector()
            {
                throw new InvalidOperationException("Root creation must use its injector owner, not borrow its pointer.");
            }

            public uint Inject(uint processId, bool inheritedHandles)
            {
                throw new InvalidOperationException("The root-forwarding proof must not perform broker injection.");
            }

            public CreateDetouredProcessStatus CreateDetouredProcess(
                string lpcwCommandLine,
                int dwCreationFlags,
                IntPtr lpEnvironment,
                string lpcwWorkingDirectory,
                SafeHandle hStdInput,
                SafeHandle hStdOutput,
                SafeHandle hStdError,
                SafeHandle hJob,
                out SafeProcessHandle phProcess,
                out SafeThreadHandle phThread,
                out int pdwProcessId,
                out int errorCode)
            {
                CreateCalls++;
                XAssert.AreEqual("owner-command /arg", lpcwCommandLine);
                XAssert.AreEqual(17, dwCreationFlags);
                XAssert.AreEqual(new IntPtr(23), lpEnvironment);
                XAssert.AreEqual("owner-working-directory", lpcwWorkingDirectory);
                XAssert.IsTrue(ReferenceEquals(m_expectedHandles[0], hStdInput));
                XAssert.IsTrue(ReferenceEquals(m_expectedHandles[1], hStdOutput));
                XAssert.IsTrue(ReferenceEquals(m_expectedHandles[2], hStdError));
                XAssert.IsTrue(ReferenceEquals(m_expectedHandles[3], hJob));

                phProcess = null;
                phThread = null;
                pdwProcessId = 12345;
                errorCode = 56789;
                return CreateDetouredProcessStatus.HandleInheritanceFailed;
            }

            public void Dispose()
            {
            }
        }
    }
}
