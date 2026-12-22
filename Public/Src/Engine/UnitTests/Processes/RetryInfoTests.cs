// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO;
using BuildXL.ProcessPipExecutor;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;

namespace Test.BuildXL.Processes
{
    public sealed class RetryInfoTests : XunitBuildXLTest
    {
        private ITestOutputHelper TestOutput { get; }

        public RetryInfoTests(ITestOutputHelper output)
            : base(output) => TestOutput = output;

        [Theory]
        [InlineData(RetryReason.ResourceExhaustion, false, true)]
        [InlineData(RetryReason.UserSpecifiedExitCode, true, false)]
        [InlineData(RetryReason.VmExecutionError, true, true)]
        [InlineData(RetryReason.RemoteFallback, false, true)]
        public void BasicTest(RetryReason reason, bool canBeRetriedInline, bool canBeRetriedByReschedule)
        {
            RetryInfo retryInfo = RetryInfo.GetDefault(reason, disableRetries: false, processWasNotStarted: false);
            Verify(retryInfo);

            using var ms = new MemoryStream();
            retryInfo.Serialize(new BinaryWriter(ms));

            ms.Seek(0, SeekOrigin.Begin);
            retryInfo = RetryInfo.Deserialize(new BinaryReader(ms));

            Verify(retryInfo);

            void Verify(RetryInfo ri)
            {
                if (canBeRetriedInline)
                {
                    XAssert.IsTrue(ri.CanBeRetriedInline());
                }

                if (canBeRetriedByReschedule)
                {
                    XAssert.IsTrue(ri.CanBeRetriedByReschedule());
                }
            }
        }

        [Theory]
        [InlineData(RetryReason.ResourceExhaustion)]
        [InlineData(RetryReason.ProcessStartFailure)]
        [InlineData(RetryReason.RemoteWorkerFailure)]
        [InlineData(RetryReason.UserSpecifiedExitCode)]
        [InlineData(RetryReason.SandboxInternalError)]
        [InlineData(RetryReason.VmExecutionError)]
        public void DisabledRetriesPreserveReasonAcrossSerialization(RetryReason reason)
        {
            var original = RetryInfo.GetDefault(reason, disableRetries: false, processWasNotStarted: false);
            var disabled = RetryInfo.GetDefault(reason, disableRetries: true, processWasNotStarted: false);
            Verify(disabled);
            Assert.NotEqual(RetryMode.None, original.RetryMode);

            using var stream = new MemoryStream();
            disabled.Serialize(new BinaryWriter(stream));
            stream.Position = 0;
            Verify(RetryInfo.Deserialize(new BinaryReader(stream)));

            void Verify(RetryInfo info)
            {
                Assert.Equal(reason, info.RetryReason);
                Assert.Equal(RetryMode.None, info.RetryMode);
                Assert.False(info.ProcessWasNotStarted);
                Assert.False(info.CanBeRetriedInline());
                Assert.False(info.CanBeRetriedByReschedule());
            }
        }

        [Fact]
        public void ProvenPrelaunchFailureCanRetryWithRetriesDisabled()
        {
            var prelaunch = RetryInfo.GetDefault(RetryReason.ProcessStartFailure, disableRetries: true, processWasNotStarted: true);

            using var stream = new MemoryStream();
            prelaunch.Serialize(new BinaryWriter(stream));
            stream.Position = 0;
            var deserialized = RetryInfo.Deserialize(new BinaryReader(stream));
            Assert.Equal(RetryReason.ProcessStartFailure, deserialized.RetryReason);
            Assert.True(deserialized.ProcessWasNotStarted);
            Assert.True(deserialized.CanBeRetriedByReschedule());
        }
    }
}
