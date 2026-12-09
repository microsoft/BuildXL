// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#ifndef COMMON_H
#define COMMON_H

// CODESYNC: Public/Src/Engine/Processes/SandboxConnectionLinuxDetours.cs
#define BxlEnvFamPath "__BUILDXL_FAM_PATH"
#define BxlMaxConcurrency "__BUILDXL_MAX_CONCURRENCY"
#define BxlEnvRootPid "__BUILDXL_ROOT_PID"
#define BxlEnvDetoursPath "__BUILDXL_DETOURS_PATH"
#define BxlPTraceRunnerPath "__BUILDXL_PTRACE_RUNNER_PATH"
#define BxlPTraceForcedProcessNames "__BUILDXL_PTRACE_FORCED_PROCESSES"
#define BxlPTraceTracedPid "__BUILDXL_TRACED_PID"
#define BxlPTraceTracedPath "__BUILDXL_TRACED_PATH"
#define BxlUnconditionallyLoadEBPF "__BUILDXL_UNCONDITIONALLY_LOAD_EBPF"
#define BxlRingBufferSizeMultiplier "__BUILDXL_RING_BUFFER_SIZE_MULTIPLIER"
// CODESYNC: Public/Src/Engine/Processes/SandboxConnectionLinuxEBPF.cs
#define BxlPipOomScoreAdjOffset "__BUILDXL_PIP_OOM_SCORE_ADJ_OFFSET"

// Test variables
// CODESYNC: Public/Src/Engine/UnitTests/Scheduler/PipExecutorTest.cs
#define BxlInjectInfraError "__BUILDXL_TEST_INJECTINFRAERROR"

#endif //COMMON_H
