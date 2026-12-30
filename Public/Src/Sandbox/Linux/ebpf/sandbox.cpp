// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

/**
 * System includes
 */
#include <algorithm>
#include <chrono>
#include <errno.h>
#include <fcntl.h>
#include <linux/version.h>
#include <linux/magic.h>
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <string>
#include <sys/mount.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/utsname.h>
#include <sys/vfs.h>
#include <sys/wait.h>
#include <unistd.h>
#include <thread>
#include <atomic>

/**
 * Libbpf, bpf skeleton, and shared bpf includes
 */
#include "bpf/bpf.h"
#include "bpf/btf.h"
#include "bpf/libbpf.h"
#include "sandbox.skel.h"

/**
 * BuildXL includes
 */
#include "EventRingBuffer.hpp"
#include "bxl_observer.hpp"
#include "ConcurrentQueue.h"
#include "SyscallHandler.h"
#include "ebpfcommon.h"
#include "ManifestIterator.h"
#include <numeric>

// Max size for the name of a bpf program
#define MAX_PROG_FULL_NAME 128

// The poison pill is used to signal the event queue thread to stop
#define POISON_PILL (ebpf_event*) -1


/** Constants */
const int PINNED_MAPS_SIZE = 11;
const char *const BPF_MOUNT_POINT = "/sys/fs/bpf";

/** Globals */
BxlObserver *g_bxl;
buildxl::linux::ebpf::SyscallHandler *g_syscallHandler;
static volatile sig_atomic_t g_stop;
static volatile int g_exit_code;
static volatile sig_atomic_t g_exit_signal_received = 0;
static volatile sig_atomic_t g_root_process_exited = 0;
int g_root_pid = 0, g_runner_pid = 0;
struct ring_buffer *g_debug_ring_buffer = nullptr;
int g_pid_map_fd, g_sandbox_options_per_pip_map_fd, g_stats_per_pip_map_fd, g_file_access_per_pip_fd, g_last_path_per_pip_fd = -1;
int g_debug_buffer_per_pip_fd, g_breakaway_processes_map_fd, g_event_cache_per_pip_fd, g_string_cache_per_pip_fd, g_neg_dentry_cache_per_pip_fd, g_breakaway_processes_per_pip_fd, g_untracked_scopes_per_pip = -1;
sem_t g_root_process_populated_semaphore;
bool g_ebpf_already_loaded, g_ebpf_should_force_ebpf_loading = false;
buildxl::common::ConcurrentQueue<ebpf_event *> g_event_queue;
pthread_t g_event_queue_thread;
void RingBufferOutOfSpaceCallback(buildxl::linux::ebpf::EventRingBuffer *eventRingBuffer);

// The active ring buffer is used to store the current ring buffer that is being polled.
std::atomic<buildxl::linux::ebpf::EventRingBuffer *> g_active_ring_buffer;

/**
 * Error logger for this program.
 */
static int LogError(const char *fmt, ...) {
    va_list args;
    va_start(args, fmt);
    g_bxl->LogErrorArgList(getpid(), fmt, args);
    va_end(args);

    return 1;
}

/** Warning logger for this program. */
static int LogWarning(const char *fmt, ...) {
    va_list args;
    va_start(args, fmt);
    g_bxl->LogWarningArgList(getpid(), fmt, args);
    va_end(args);

    return 1;
}

bool IsBpfFileSystemMounted() {
    struct statfs fileSystemInfo = {};
    if (statfs(BPF_MOUNT_POINT, &fileSystemInfo) != 0) {
        return false;
    }

    return fileSystemInfo.f_type == BPF_FS_MAGIC;
}

bool EnsureBpfFileSystemMounted() {
    if (IsBpfFileSystemMounted()) {
        return true;
    }

    if (mount("bpf", BPF_MOUNT_POINT, "bpf", 0, nullptr) == 0) {
        return true;
    }

    int savedErrno = errno;
    if (savedErrno == EBUSY && IsBpfFileSystemMounted()) {
        return true;
    }

    LogError("Failed to mount the BPF filesystem at '%s': %s\n", BPF_MOUNT_POINT, strerror(savedErrno));
    return false;
}

/**
 * Reads securityfs's comma-separated active LSM list, setting active only on success.
 * Returns zero or a negative errno; an unreadable or incomplete list is not evidence that BPF LSM is inactive.
 */
int ReadActiveBpfLsm(const char *path, bool *active) {
    FILE *file = fopen(path, "r");
    if (!file) {
        return -errno;
    }

    char modules[4096];
    if (!fgets(modules, sizeof(modules), file)) {
        int error = ferror(file) ? errno : EINVAL;
        fclose(file);
        return -error;
    }

    // Reject truncation rather than incorrectly conclude that bpf is absent from the unread suffix.
    bool complete = strchr(modules, '\n') != nullptr || feof(file);
    if (fclose(file) != 0) {
        return -errno;
    }

    if (!complete) {
        return -EOVERFLOW;
    }

    // Match an entire module name, not a substring of another LSM's name.
    *active = false;
    char *state;
    for (char *module = strtok_r(modules, ",\n", &state); module != nullptr; module = strtok_r(nullptr, ",\n", &state)) {
        if (strcmp(module, "bpf") == 0) {
            *active = true;
            break;
        }
    }
    return 0;
}

/**
 * Determines runtime activation, not merely whether CONFIG_BPF_LSM compiled support into the kernel.
 * Uses the existing securityfs mount when available, otherwise mounts it temporarily at a unique directory.
 */
int IsBpfLsmActive(bool *active) {
    int error = ReadActiveBpfLsm("/sys/kernel/security/lsm", active);
    // Only a missing path justifies trying another mount; permission and read errors must remain failures.
    if (error != -ENOENT) {
        return error;
    }

    // WSL may not mount securityfs. Use the runner's existing mount capability without mounting over
    // /sys/kernel/security or changing which LSMs are active.
    char directory[] = "/tmp/buildxl-lsm-XXXXXX";
    if (!mkdtemp(directory)) {
        return -errno;
    }
    if (mount("securityfs", directory, "securityfs", MS_RDONLY | MS_NOSUID | MS_NODEV | MS_NOEXEC, nullptr) != 0) {
        error = -errno;
        if (rmdir(directory) != 0) {
            LogError("Failed to remove temporary securityfs directory '%s': %s\n", directory, strerror(errno));
        }
        return error;
    }

    std::string path = std::string(directory) + "/lsm";
    error = ReadActiveBpfLsm(path.c_str(), active);
    // Restore the mount layout even if reading the list failed. Cleanup failures are also fatal.
    if (umount(directory) != 0) {
        int savedErrno = errno;
        LogError("Failed to unmount temporary securityfs at '%s': %s\n", directory, strerror(savedErrno));
        return -savedErrno;
    }
    if (rmdir(directory) != 0) {
        int savedErrno = errno;
        LogError("Failed to remove temporary securityfs directory '%s': %s\n", directory, strerror(savedErrno));
        return -savedErrno;
    }

    return error;
}

/**
 * Exec capture needs a sleepable BPF entry point so bpf_copy_from_user can fault in user pages,
 * particularly when reading process arguments. We therefore select between two sets of hooks:
 *
 * The WSL kernels we checked have BPF LSM active but CONFIG_FUNCTION_ERROR_INJECTION disabled.
 * Their execve/execveat syscall entry points reject sleepable fentry attachments, so we use
 * the sleepable BPF LSM bprm_creds_for_exec hook, whose authorization is independent of that option.
 *
 * The AzureLinux3 and Ubuntu 22.04/24.04/26.04 generic kernel defaults we checked compile BPF LSM
 * support but do not activate it. They enable CONFIG_FUNCTION_ERROR_INJECTION, which registers
 * the syscall wrappers' ALLOW_ERROR_INJECTION annotations. The kernel also uses that registry
 * to authorize sleepable BPF tracing attachments, allowing fentry.s on execve and execveat.
 *
 * These are distro defaults, not invariants: select using the actual active LSM list, not the
 * distro name or CONFIG_BPF_LSM alone. Enable either the LSM hook or both syscall hooks, never both
 * paths; argument copying, breakaway matching, reporting, and cleanup remain shared.
 */
int SetExecAutoLoad(struct sandbox_bpf *skel) {
    // An LSM program can attach without being called if bpf is absent from the active list.
    bool active;
    int error = IsBpfLsmActive(&active);
    if (error != 0) {
        LogError("Failed to determine whether BPF LSM is active: %s\n", strerror(-error));
        return error;
    }

    // The LSM hook does not depend on syscall sleepability authorization (e.g. CONFIG_FUNCTION_ERROR_INJECTION).
    // Disable the other path to avoid duplicate exec events and breakaway decisions.
    error = bpf_program__set_autoload(skel->progs.bprm_creds_for_exec_enter, active);

    if (error == 0) {
        error = bpf_program__set_autoload(skel->progs.execve_enter, !active);
    }
    if (error == 0) {
        error = bpf_program__set_autoload(skel->progs.execveat_enter, !active);
    }
    if (error != 0) {
        LogError("Failed to select exec capture programs: %s\n", strerror(-error));
        return error;
    }

    g_bxl->LogDebug(getpid(), "Capturing exec arguments using %s", active ? "sleepable BPF LSM" : "sleepable syscall tracing");
    return 0;
}

/**
 * Callback function that is called when the ring buffer capacity is exceeded.
 * It creates a new overflow event buffer and replaces the current ring buffer in the outer map
 * with the new overflow buffer.
 */
void RingBufferOutOfSpaceCallback(buildxl::linux::ebpf::EventRingBuffer *eventRingBuffer) {

    // Create a new overflow buffer to handle the overflow of the current ring buffer.
    buildxl::linux::ebpf::OverflowEventRingBuffer *overflow_buffer = new buildxl::linux::ebpf::OverflowEventRingBuffer(
        g_bxl, 
        &g_root_process_exited, 
        g_event_queue, 
        RingBufferOutOfSpaceCallback,
        eventRingBuffer);

    // If the overflow failed to initialize, we just return without doing the swapping. The build might still succeed, since the ringbuffer has not overflowed yet.
    // This is a very unlikely scenario though, an initialization failure is usually caused by not being able to create a new ring buffer due to out of memory or similar issues.
    if (overflow_buffer->Initialize())
    {
        delete overflow_buffer;
        return;
    }

    int ring_buffer_fd = overflow_buffer->GetRingBufferFd();

    // Replace the file access ring buffer. This action immediately alleviates the pressure on the current ring buffer.
    int key = g_runner_pid;
    if (bpf_map_update_elem(g_file_access_per_pip_fd, &key, &ring_buffer_fd, BPF_ANY))
    {
        LogError("Failed to replace file access ring buffer to outer map for runner PID %d: %s\n", key, strerror(errno));
        overflow_buffer->NotifyDeactivated();
        delete overflow_buffer;
        return;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Swapped file access ring buffer for runner PID %d from %d to %d", key, eventRingBuffer->GetId(), overflow_buffer->GetId());
    }

    // Start the overflow buffer polling thread to start emptying the new ring buffer.
    overflow_buffer->NotifyActivated();

    // Swap the active ring buffer to the new overflow buffer. We keep the active ring buffer on this global variable so we can finally
    // wait for it to be done when the runner is about to exit.
    g_active_ring_buffer.store(overflow_buffer);

    // Notify the previous buffer that it has been deactivated.
    // This will cause it to wait for the grace period to be over and then move the events from the overflow queue to the main event queue.
    // After the grace period is over, the overflow buffer will automatically release the associated ring buffer.
    eventRingBuffer->NotifyDeactivated();
}

/**
 * Forward messages emitted by libbpf to BuildXL.
 *
 * Fallback to stderr in case BxlObserver is not initialized.
 */
static int LibBpfPrintFn(enum libbpf_print_level level, const char *format, va_list args) {
    // We only care about warnings and errors
    if (level <= LIBBPF_WARN) {
        if (g_bxl == nullptr) {
            // fallback to stderr if bxl is not initialized
            return vfprintf(stderr, format, args);
        }

        // libbpf log messages occasionally contain new line characters.
        // BuildXL does not send these, but it's necessary to render these
        // so that the log message is readable.
        // Render the formatted message, split it and send it line by line.
        va_list args_copy;
        va_copy(args_copy, args); // calling vsprintf will consume the va_list, copy it to use again.
        int buffer_size = vsnprintf(nullptr, 0, format, args);

        char *buffer = new char[buffer_size + 1];
        vsnprintf(buffer, buffer_size, format, args_copy);
        va_end(args_copy);

        // Split the buffer by new lines and send each line separately
        std::stringstream stream(buffer);
        std::string line;
        while (std::getline(stream, line, '\n')) {
            // We log everything from warning and above as an error for now
            g_bxl->LogError(getpid(), "%s", line.c_str());
        }

        delete[] buffer;

        return buffer_size;
    }

    return 0;
}

/**
 * Perform libbpf related cleanup.
 */
void Cleanup(struct sandbox_bpf *skel) {
    // Unload EBPF programs if this runner was the one loading them to begin with
    if (g_ebpf_should_force_ebpf_loading || !g_ebpf_already_loaded) {
        sandbox_bpf::destroy(skel);
    }
}

static inline __u64 ptr_to_u64(const void *ptr)
{
	return (__u64)(unsigned long)ptr;
}

/** Retrieves the program full name of a given bpf_prog_info */
void GetProgramFullName(const struct bpf_prog_info *prog_info, int prog_fd, char *name_buff, size_t buff_len)
{
    const char *prog_name = prog_info->name;
    const struct btf_type *func_type;
    struct bpf_func_info finfo = {};
    struct bpf_prog_info info = {};
    __u32 info_len = sizeof(info);
    struct btf *prog_btf = NULL;

    // If the name is 16 chars or left, it is already contained in the info object
    if (buff_len <= BPF_OBJ_NAME_LEN || strlen(prog_info->name) < BPF_OBJ_NAME_LEN - 1) {
        goto copy_name;
    }

    if (!prog_info->btf_id || prog_info->nr_func_info == 0) {
        goto copy_name;
    }

    info.nr_func_info = 1;
    info.func_info_rec_size = prog_info->func_info_rec_size;
    if (info.func_info_rec_size > sizeof(finfo)) {
        info.func_info_rec_size = sizeof(finfo);
    }
    info.func_info = ptr_to_u64(&finfo);

    // Retrieve full info of the program
    if (bpf_prog_get_info_by_fd(prog_fd, &info, &info_len)) {
        goto copy_name;
    }

    // Load corresponding BTF object
    prog_btf = btf__load_from_kernel_by_id(info.btf_id);
    if (!prog_btf) {
        goto copy_name;
    }

    // Retrieve the function associated to the program and get the name
    func_type = btf__type_by_id(prog_btf, finfo.type_id);
    if (!func_type || !btf_is_func(func_type)) {
        goto copy_name;
    }

    prog_name = btf__name_by_offset(prog_btf, func_type->name_off);

    copy_name:
    snprintf(name_buff, buff_len, "%s", prog_name);

    if (prog_btf) {
        btf__free(prog_btf);
    }
}

/**
 * Retrieves the file descriptor of a BPF program by its name.
 * The given program_name should be smaller than MAX_PROG_FULL_NAME. This is an arbitrary size, it can be increased if needed.
 */
int GetProgramFd(const char* program_name)
{
    assert(strlen(program_name) < MAX_PROG_FULL_NAME && "program_name exceeds MAX_PROG_FULL_NAME, no match is possible");

    __u32 id = 0;
    int err, fd = 0;
    char prog_name[MAX_PROG_FULL_NAME];

    // Iterate over all bpf programs
    while (true) {
        err = bpf_prog_get_next_id(id, &id);
        if (err) {
            break;
        }

        fd = bpf_prog_get_fd_by_id(id);
        if (fd < 0) {
            continue;
        }

        // We got a program with a valid file descriptor, retrieve its info
        struct bpf_prog_info info = {};
        __u32 len = sizeof(info);

        err = bpf_obj_get_info_by_fd(fd, &info, &len);
        if (err || !info.name)
        {
            continue;
        }
        // Check whether we find a program that is our loading witness
        // (this is just an arbitrarily picked program among all the ones we load)
        GetProgramFullName(&info, fd, prog_name, sizeof(prog_name));

        if (strcmp(prog_name, program_name) == 0) {
            return fd;
        }

        close(fd);
	}

    return -1;
}

/**
 * Retrieves the current process namespace level by calling a custom bpf program.
 */
int GetCurrentProcessNamespaceLevel() {
    LIBBPF_OPTS(bpf_test_run_opts, test_run_opts);

    int get_current_namespace_level = GetProgramFd("get_current_namespace_level");

    if (get_current_namespace_level < 0) {
        g_bxl->LogError(getpid(), "Failed to get fd for get_current_namespace_level program: %s", strerror(errno));
        return -1;
    }

    int err = bpf_prog_test_run_opts(get_current_namespace_level, &test_run_opts);
    close(get_current_namespace_level);

    if (err) {
        g_bxl->LogError(getpid(), "Failed to run get_current_namespace_level program: %s", strerror(errno));
        return -1;
    }

    return test_run_opts.retval;
}


bool ShouldForceEBPFLoading()
{
    // If the environment variable is set, we always load EBPF. Mostly for testing purposes.
    if (getenv(BxlUnconditionallyLoadEBPF) != nullptr) {
        g_bxl->LogDebug(getpid(), "Unconditionally loading EBPF programs because environment variable %s is set", BxlUnconditionallyLoadEBPF);
        return true;
    }

    return false;
}

/**
 * Whether EBPF loading already happened (by running an instance of this runner)
 */
bool IsEbpfAlreadyLoaded()
{
    __u32 id = 0;
    int err, fd = 0;
    char prog_name[MAX_PROG_FULL_NAME];

    // Iterate over all bpf programs
    while (true) {
        err = bpf_prog_get_next_id(id, &id);
        if (err) {
            break;
        }

        fd = bpf_prog_get_fd_by_id(id);
        if (fd < 0) {
            continue;
        }

        // We got a program with a valid file descriptor, retrieve its info
        struct bpf_prog_info info = {};
        __u32 len = sizeof(info);

        err = bpf_obj_get_info_by_fd(fd, &info, &len);
        if (err || !info.name)
        {
            continue;
        }
        // Check whether we find a program that is our loading witness
        // (this is just an arbitrarily picked program among all the ones we load)
        GetProgramFullName(&info, fd, prog_name, sizeof(prog_name));

        if (strcmp(prog_name, EXPAND_AND_STRINGIFY(LOADING_WITNESS)) == 0) {
            close(fd);
            return true;
        }

        close(fd);
	}

    return false;
}

/**
 * Handles SigIntHandler signal.
 */
void SigIntHandler(int signo) {
    g_exit_signal_received = 1;
    // If the root process exited, we might be waiting for orphaned children to exit.
    // In that case, we don't want to forward the signal to the root process, since by
    // setting g_exit_signal_received above, the runner will shortly end naturally.
    if (g_root_process_exited) {
        return;
    }

    // Otherwise, if the root process hasn't exited, forward the signal to it
    if (g_root_pid != 0) {
        kill(g_root_pid, signo);
    }
}

/**
 * Handles a provided ebpf event.
 */
void HandleEvent(ebpf_event *event) {
    g_syscallHandler->LogDebugEvent(event);

    switch (event->metadata.event_type) {
        case EXEC:
            g_syscallHandler->HandleExecEvent((const ebpf_event_exec *)event);
            break;
        case SINGLE_PATH:
        case SINGLE_PATH_WITH_ERROR:
            g_syscallHandler->HandleSingleEvent(event);
            break;
        case SINGLE_PATH_WITH_CPID:
            g_syscallHandler->HandleSingleEvent((const ebpf_event_cpid *)event);
            break;
        case DOUBLE_PATH:
            g_syscallHandler->HandleDoubleEvent((const ebpf_event_double *)event);
            break;
        case DEBUG:
            g_syscallHandler->HandleDebugEvent((const ebpf_event_debug *)event);
            break;
        case DIAGNOSTICS:
            g_syscallHandler->HandleDiagnosticsEvent((const ebpf_diagnostics *)event);
            break;
        default:
            LogError("Unhandled event type %d", event->metadata.event_type);
            break;
    }
}

/**
 * Callback function for event handling thread
 */
void *HandleEventQueue(void *arg) {
    while (true) {
        ebpf_event* event = nullptr;
        while (!g_event_queue.Dequeue(event)) {
        }

        if (event == POISON_PILL) {
            // Received poison pill: exit the thread.
            break;
        }

        if (event) {
            HandleEvent(event);
            free(event);
        }
    }

    pthread_exit(NULL);
}

/* Consumes any remaining items in the debug ring buffer */
void FlushDebugRingBufferEvents()
{
    int res;
    // Let's account for interrupted system calls
    // and retry until we consume everything
    do {
        res = ring_buffer__consume(g_debug_ring_buffer);
    } while (res == -EINTR);
}

int PopulateOptionsMapFromFam()
{
    // TODO: assert that pid fd is valid
    // TODO: assert root_pid is valid
    int key = g_runner_pid;
    sandbox_options options = {
        .root_pid = g_root_pid,
        .is_monitoring_child_processes = g_bxl->IsMonitoringChildProcesses(),
        .has_breakaway_rules = !g_bxl->GetBreakawayChildProcesses().empty(),
        .report_process_args = g_bxl->IsReportingProcessArgs(),
        .enable_diagnostics = g_bxl->LogDebugEnabled(),
        .security_inode_getattr_is_probe = g_bxl->ShouldSecurityInodeGetattrBeProbe()
    };

    if (bpf_map_update_elem(g_sandbox_options_per_pip_map_fd, &key, &options, BPF_ANY))
    {
        g_bxl->LogDebug(getpid(), "Can't add options to map: %s", strerror(errno));
        return 1;
    }

    return 0;
}

/**
 * Offset requested by the engine to add to the pip's OOM score adjustment. Read and removed from the environment
 * before the pip starts, so the pip does not see it. The engine always sets the variable (0 when disabled), so the
 * raise cannot be enabled by a value inherited from the pip's environment.
 */
static int g_pip_oom_score_adj_offset = 0;

static void ReadPipOomScoreAdjustmentOffset() {
    const char *offset = getenv(BxlPipOomScoreAdjOffset);
    if (offset != nullptr) {
        g_pip_oom_score_adj_offset = atoi(offset);
        unsetenv(BxlPipOomScoreAdjOffset);
    }
}

/**
 * Raises the OOM score adjustment of the forked, not yet executing, pip root by the requested offset, so the kernel
 * OOM killer prefers the pip process tree over the engine and this runner. Descendants inherit the score.
 * A failure is only reported, and the pip still runs with the inherited score.
 */
static void RaisePipOomScoreAdjustment(pid_t pid) {
    if (g_pip_oom_score_adj_offset <= 0) {
        return;
    }

    // The maximum oom_score_adj (OOM_SCORE_ADJ_MAX).
    const int maxScore = 1000;
    int score = 0;
    FILE *self = fopen("/proc/self/oom_score_adj", "r");
    bool succeeded = self != nullptr && fscanf(self, "%d", &score) == 1;
    if (self != nullptr) {
        fclose(self);
    }

    score = std::min(score + g_pip_oom_score_adj_offset, maxScore);
    std::string path = "/proc/" + std::to_string(pid) + "/oom_score_adj";
    std::string value = std::to_string(score);
    int fd = succeeded ? open(path.c_str(), O_WRONLY | O_CLOEXEC) : -1;
    succeeded = fd != -1 && write(fd, value.c_str(), value.size()) == (ssize_t)value.size();
    int error = errno;
    if (fd != -1) {
        close(fd);
    }

    if (!succeeded) {
        g_bxl->LogInfo(getpid(), "Could not raise the pip's OOM score adjustment by %d, so the pip keeps the inherited score: %s", g_pip_oom_score_adj_offset, strerror(error));
    }
}

/**
 * Start process and update PID table with root process PID.
 */
int RunRootProcess(const char *file, char *const argv[], char *const envp[]) {
    // Place a semaphore in shared memory, so both parent and child can see it
    // This semaphore is used so the pid representing the root of the pip can be retrieved
    // and added into the bpf pid map before the pip root actually starts running
    sem_t* pid_added_semaphore = (sem_t*) mmap(NULL, sizeof(*pid_added_semaphore), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANONYMOUS, -1, 0);
    if (pid_added_semaphore == MAP_FAILED)
    {
        return -1;
    }

    // The semaphore is initialized locked
    if (sem_init(pid_added_semaphore, /* shared */ 1, /* initial value */ 0) == -1)
    {
        g_bxl->LogDebug(getpid(), "Can't init semaphore");
        return -1;
    }

    pid_t pid = fork();
    if (pid == 0) {
        // Child
        // Wait on the semaphore to make sure the parent process has already populated the map
        sem_wait(pid_added_semaphore);
        // Now the child's pid is populated and we can proceed
        sem_post(pid_added_semaphore);
        sem_destroy(pid_added_semaphore);

        execve(file, argv, envp);
        return -1;
    }
    else  {
        g_root_pid = pid;
        g_syscallHandler = new buildxl::linux::ebpf::SyscallHandler(g_bxl, g_root_pid, g_runner_pid, file, &g_active_ring_buffer, g_stats_per_pip_map_fd);
        // Signal that the root pid is already populated
        sem_post(&g_root_process_populated_semaphore);

        // Add child pid to the pid map, associating it with pid of the runner for this pip.
        int key = g_runner_pid;
        if (bpf_map_update_elem(g_pid_map_fd, &g_root_pid, &key, BPF_ANY))
        {
            g_bxl->LogDebug(getpid(), "Can't add new pip id to map: %s", strerror(errno));
            return 1;
        }

        // Root pid must be set before calling this function
        if (PopulateOptionsMapFromFam())
        {
            // Error has been logged already
            return 1;
        }

        // The child is still blocked on the semaphore, so the score is set before the pip runs or forks.
        RaisePipOomScoreAdjustment(pid);
        
        // Unlock the semaphore so the child process can proceed
        sem_post(pid_added_semaphore);
    }

    return 0;
}

/**
 * Deletes a per-pip map for the provided key.
 * This is used to remove the reference to the pip from the outer per-pip maps.
 * If the map is not found, we log an error only if emitErrors is true.
 */
int DeletePerPipMap(int map_per_pip_fd, int key, const char *description, bool errorOnNotFound)
{
    if (bpf_map_delete_elem(map_per_pip_fd, &key) && errorOnNotFound)
    {
            LogError("Error deleting map '%s' for runner PID %d:%s\n", description, key, strerror(errno));
            return 1;
    }

    return 0;
}

/**
 * Wait for the process tree to exit and perform clean up operations.
 * Observe that process tree is defined as the root process and all its children that were ever spawned under that tree.
 * This means we will also wait for any orphaned children that is not technically part of the OS process tree.
 */
void *WaitForProcessTreeToExit(void *argv) {
    int status = 0;

    // Wait until the root pid has been populated
    sem_wait(&g_root_process_populated_semaphore);
    assert(g_root_pid != 0);

    while (true) {
        int ret = waitpid(g_root_pid, &status, 0);

        if (ret == -1) {
            // this case shouldn't happen, but it usually means the child process
            // has already exit without us knowing about it
            g_exit_code = 0;
            break;
        }

        // Handle normal termination and termination by signal
        // WIFEXITED indicates a normal exit
        // WIFSIGNALED indicates an abnormal exit by signal
        // Other signals such as SIGSTOP and SIGCONT are ignored here because
        // they do not result in program termination.
        if (WIFEXITED(status)) {
            // Root process had a normal exit
            g_exit_code = WEXITSTATUS(status);
            break;
        }
        else if (WIFSIGNALED(status)) {
            // Root process was terminated by a signal
            // The exit code is set to that signal
            g_exit_code = WTERMSIG(status);
            break;
        }
    }

    g_root_process_exited = 1;

    // Now wait for all the children to exit. This include orphaned children. But it does not include breakaway processes
    // (the syscall handler takes care of tracking all this)
    // If an exit signal is received, let the loop exit so the runner can exit gracefully, preserving the original exit code 
    // (since we don't want the runner to be killed because of orphaned children, which, as seen from the outside, are not part of the 
    // process tree anymore)
    while (!g_exit_signal_received) {
        // Since we control the ring buffer wake up frequency from the kernel side, there is always the chance
        // of a tail of events that are waiting to be flushed.
        if (g_syscallHandler->WaitForNoActiveProcesses(100) == 0) {
            // No more children to wait for
            break;
        };
    }
    
    g_stop = 1;

    return NULL;
}

/**
 * Populates a set of breakaway processes from the file access manifest to be used by the kernel side.
 */
int PopulateBreakawayProcessesMap() {
    auto breakaway_processes = g_bxl->GetBreakawayChildProcesses();
    auto breakaway_processes_count = std::min(breakaway_processes.size(), static_cast<size_t>(MAX_BREAKAWAY_PROCESSES));;

    for (int i = 0; i < breakaway_processes_count; i++) {
        breakaway_process process = {0};
        strncpy(process.tool, breakaway_processes[i].GetExecutable().c_str(), sizeof(process.tool));
        process.tool_len = breakaway_processes[i].GetExecutable().length();
        strncpy(process.arguments, breakaway_processes[i].GetRequiredArgs().c_str(), sizeof(process.arguments));
        process.arguments_len = breakaway_processes[i].GetRequiredArgs().length();
        process.args_ignore_case = breakaway_processes[i].GetRequiredArgsIgnoreCase();

        if (bpf_map_update_elem(g_breakaway_processes_map_fd, &i, &process, BPF_ANY))
        {
            LogError("Could not add breakaway process");
            return -1;            
        }
    }

    return 0;
}

/**
 * Populate the untracked scopes map with the specified untracked scopes.
 * Returns the file descriptor of the untracked scopes map, or -1 on error.
 */
int PopulateUntrackedScopesMap(int key) {

    std::vector<std::string> untrackedScopes;
    
    // We are going to iterate over the manifest tree in order to retrieve the untracked scopes
    // We only care about the scope policy (not the path policy) of nodes: we want to avoid sending accesses that fall
    // under scopes. Checking for point untracked paths is not going to buy us much.
    // We also make a simplifying assumption: we'll only check untracked leaf nodes, even though the manifest supports untracking
    // a cone but tracking a sub-cone. In theory we may miss some untracked cones, but in practice a pip does not allow defining
    // anything under an untracked scope.
    ManifestIterator iterator(g_bxl->GetFileAccessManifest()->GetManifestTreeRoot());
    do {
        const PCManifestRecord current = iterator.GetCurrent();

        // We only care about leaves
        if (current->BucketCount > 0) {
            continue;
        }

        // Check whether the cone policy represents an untracked one
        auto conePolicy = current->GetConePolicy();
        if (((conePolicy & FileAccessPolicy_AllowAll) == FileAccessPolicy_AllowAll) && ((conePolicy & FileAccessPolicy_ReportAccess) == 0))
        {
            // The path should always end with a separator by virtue of how the iterator works
            // This avoids things like /foo matching /foobar (so we always insert /foo/)
            std::string untrackedScope = iterator.GetCurrentPath();
            
            // We have a hardcoded limit of 256 bytes per path in the ebpf trie. If the path is longer than that, just skip it.
            // This is an optimization so the kernel doesn't send events representing untracked scopes (which are immediately discarded). So
            // missing a path is not a correctness issue
            if (untrackedScope.length() >= MAX_LPM_PATH_LEN) {
                g_bxl->LogDebug(getpid(), "Untracked scope path '%s' is too long. Max length is %d", untrackedScope.c_str(), MAX_LPM_PATH_LEN);
                continue;
            }

            untrackedScopes.push_back(untrackedScope);
        }
    } while (iterator.MoveNext());

    // If there are no untracked scopes, just return early without creating any inner map. Bpf doesn't like us creating a map
    // with 0 entries, and artificially creating a non-empty map doesn't make much sense.
    if (untrackedScopes.empty()) {
        return 0;
    }

    LIBBPF_OPTS(bpf_map_create_opts, untracked_scopes_options);
    untracked_scopes_options.map_flags = BPF_F_NO_PREALLOC;
    int untracked_scopes = bpf_map_create(
        BPF_MAP_TYPE_LPM_TRIE,
        "untracked_scopes",
        sizeof(struct untracked_path_key),
        sizeof(short),
        untrackedScopes.size(),
        &untracked_scopes_options);

    if (untracked_scopes < 0)
    {
        LogError("Failed to create untracked scopes map: [%d]%s\n", errno, strerror(errno));
        return -1;
    }

    // Iterate over the untracked scopes and add them to the map
    for (int i = 0 ; i < untrackedScopes.size(); i++)
    {
        const std::string& untrackedScope = untrackedScopes[i];
        struct untracked_path_key untracked_key = {0};
        // We do not store the null terminator on the key, and length() doesn't account for it
        strncpy(untracked_key.path, untrackedScope.c_str(), untrackedScope.length());
        untracked_key.prefixlen = untrackedScope.length() * 8;

        int result = bpf_map_update_elem(untracked_scopes, &untracked_key, &NO_VALUE, BPF_ANY);
        if (result)
        {
            // We are getting spurious ENOEM when adding elements to the trie, even though the map is created successfully and other elements are added fine.
            // Let's wait a bit and retry once
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
            result = bpf_map_update_elem(untracked_scopes, &untracked_key, &NO_VALUE, BPF_ANY);
            if (result) {
                // We log a warning and continue, since this is not a critical failure (we will send unnecessary events from kernel to user side).
                // The warning should enable us to spot this in telemetry and investigate further.
                // TODO: switch it back to an error whenever we figure out why this happens.
                LogWarning("Could not add untracked scope for path %s: [%d]%s", untrackedScope.c_str(), errno, strerror(errno));
                // return -1;
            }
        }
    }

    // Add the untracked scopes inner map to the per-pip outer map
    if (bpf_map_update_elem(g_untracked_scopes_per_pip, &key, &untracked_scopes, BPF_ANY))
    {
        LogError("Failed to add untracked scopes map to outer map for runner PID %d: %s\n", key, strerror(errno));
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added untracked scopes map %d", key);
    }

    return 0;
}

/**
 * Block on the debug event ring buffer and handle debug events.
 */
void *PollDebugBuffer(void *arg) {
    while (!g_stop) {
        int err = ring_buffer__poll(g_debug_ring_buffer, /* timeout_ms */ 1000);
        if (err == -EINTR) {
            err = 0;
            break;
        }
        if (err < 0) {
            LogError("Error polling debug ring buffer %d\n", err);
            break;
        }
    }

    return NULL;
}

/**
 * Removes stale pinned maps that are incompatible with the current skeleton.
 *
 * When the engine is updated and map definitions change (e.g., a struct gets a new field,
 * max_entries changes, etc.), previously pinned maps become incompatible. libbpf's load()
 * will fail with "parameter mismatch" when it tries to reuse them. This function detects
 * the mismatch and unlinks the stale pins so load() can create fresh maps.
 */
int UnpinStaleMaps(struct sandbox_bpf *skel) {
    struct bpf_map *map;

    bpf_object__for_each_map(map, skel->obj) {
        const char *pin_path = bpf_map__get_pin_path(map);
        // We only care about pinned maps
        if (!pin_path) {
            continue;
        }

        // Try to open the existing pinned map
        int pin_fd = bpf_obj_get(pin_path);
        if (pin_fd < 0) {
            // No pinned map at this path — nothing to clean up
            continue;
        }

        // Get info about the pinned map
        struct bpf_map_info info = {};
        __u32 info_len = sizeof(info);
        int err = bpf_obj_get_info_by_fd(pin_fd, &info, &info_len);
        int saved_errno = errno;
        close(pin_fd);

        if (err) {
            // Can't inspect it — unpin defensively
            g_bxl->LogDebug(getpid(), "Cannot inspect pinned map '%s', unlinking: %s", pin_path, strerror(saved_errno));
            if (unlink(pin_path) != 0) {
                LogError("Failed to unlink pinned map '%s': %s", pin_path, strerror(errno));
                return -1;
            }
            continue;
        }

        // Compare the pinned map's parameters with what the skeleton expects.
        // Any mismatch means the map definition changed and the stale pin must go.
        bool mismatch = false;
        mismatch |= (info.type != bpf_map__type(map));
        mismatch |= (info.key_size != bpf_map__key_size(map));
        mismatch |= (info.value_size != bpf_map__value_size(map));
        mismatch |= (info.max_entries != bpf_map__max_entries(map));

        if (mismatch) {
            g_bxl->LogDebug(getpid(),
                "Unpinning stale map '%s' (type:%u->%u, key:%u->%u, val:%u->%u, max:%u->%u)",
                bpf_map__name(map),
                info.type, bpf_map__type(map),
                info.key_size, bpf_map__key_size(map),
                info.value_size, bpf_map__value_size(map),
                info.max_entries, bpf_map__max_entries(map));
            if (unlink(pin_path) != 0) {
                LogError("Failed to unlink stale pinned map '%s': %s", pin_path, strerror(errno));
                return -1;
            }
        }
    }

    return 0;
}

// Reuses the pinned maps, assuming bpf is already loaded.
int ReuseMaps(struct sandbox_bpf *skel) {
    // These are the `PINNED_MAPS_SIZE` pinned maps we have. Retrieve their pin paths and reuse them
    bpf_map* pinned_maps[PINNED_MAPS_SIZE] = {
        skel->maps.pid_map, 
        skel->maps.file_access_per_pip, 
        skel->maps.debug_buffer_per_pip,
        skel->maps.breakaway_processes_per_pip,
        skel->maps.sandbox_options_per_pip,
        skel->maps.event_cache_per_pip,
        skel->maps.string_cache_per_pip,
        skel->maps.neg_dentry_cache_per_pip,
        skel->maps.stats_per_pip,
        skel->maps.last_path_per_pip,
        skel->maps.untracked_scopes_per_pip
    };

    for (int i = 0 ; i < PINNED_MAPS_SIZE; i++)
    {
        bpf_map* pinned_map = pinned_maps[i];
        int pin_fd = bpf_obj_get(bpf_map__get_pin_path(pinned_map));
        if (pin_fd < 0)
        {
            LogError("Error getting pin path: %s\n", strerror(errno));
            return -1;    
        }
        int err = bpf_map__reuse_fd(pinned_map, pin_fd);
        close(pin_fd);
        if (err)
        {
            LogError("Cannot reuse pinned map\n");
            return -1;    
        }
    }

    return 0;
}

// Sets up the global file descriptors for the per-pip maps.
int BindPerPipMaps(struct sandbox_bpf *skel) {
    // Retrieve sandbox options map
    g_sandbox_options_per_pip_map_fd = bpf_object__find_map_fd_by_name(skel->obj, "sandbox_options_per_pip");
    if (g_sandbox_options_per_pip_map_fd < 0) {
        LogError("finding sandbox_options_per_pip in obj file failed\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip file access outer map and create the file access ring buffer
    g_file_access_per_pip_fd = bpf_object__find_map_fd_by_name(skel->obj, "file_access_per_pip");
    if (g_file_access_per_pip_fd < 0) {
        LogError("finding file_access_per_pip in obj file failed\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip debug ring buffer and create a debug ring buffer for the current pip
    g_debug_buffer_per_pip_fd =  bpf_object__find_map_fd_by_name(skel->obj, "debug_buffer_per_pip");
    if (g_debug_buffer_per_pip_fd < 0)
    {
        LogError("Failed to retrieve debug ring buffer per pip\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip event cache and create an event cache for the current pip
    g_event_cache_per_pip_fd =  bpf_object__find_map_fd_by_name(skel->obj, "event_cache_per_pip");
    if (g_event_cache_per_pip_fd < 0)
    {
        LogError("Failed to retrieve event cache per pip\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip string cache and create a string cache for the current pip
    g_string_cache_per_pip_fd = bpf_object__find_map_fd_by_name(skel->obj, "string_cache_per_pip");
    if (g_string_cache_per_pip_fd < 0)
    {
        LogError("Failed to retrieve string cache per pip\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip negative dentry cache
    g_neg_dentry_cache_per_pip_fd = bpf_object__find_map_fd_by_name(skel->obj, "neg_dentry_cache_per_pip");
    if (g_neg_dentry_cache_per_pip_fd < 0)
    {
        LogError("Failed to retrieve negative dentry cache per pip\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip stats map
    g_stats_per_pip_map_fd = bpf_object__find_map_fd_by_name(skel->obj, "stats_per_pip");
    if (g_stats_per_pip_map_fd < 0)
    {
        LogError("Failed to retrieve stats per pip\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the per-pip breakaway process map
    g_breakaway_processes_per_pip_fd = bpf_object__find_map_fd_by_name(skel->obj, "breakaway_processes_per_pip");
    if (g_breakaway_processes_per_pip_fd < 0) {
        LogError("Finding breakaway_processes per pip in bpf object failed.\n");
        Cleanup(skel);
        return -1;
    }

    g_last_path_per_pip_fd = bpf_object__find_map_fd_by_name(skel->obj, "last_path_per_pip");
    if (g_last_path_per_pip_fd < 0) {
        LogError("Finding last_path_per_pip in bpf object failed.\n");
        Cleanup(skel);
        return -1;
    }

    g_untracked_scopes_per_pip = bpf_object__find_map_fd_by_name(skel->obj, "untracked_scopes_per_pip");
    if (g_untracked_scopes_per_pip < 0) {
        LogError("Finding untracked_scopes_per_pip in bpf object failed.\n");
        Cleanup(skel);
        return -1;
    }

    return 0;
}

/**
 * Callback for debug event ring buffer.
 */
int HandleDebugEvents(void *ctx, void *data, size_t data_sz) {
    // Copy event data to local queue to free space from the shared ring buffer for more kernel events.
    ebpf_event *new_event = (ebpf_event *)malloc(data_sz);

    if (!new_event) {
        LogError("Failed to allocate memory for event\n");
        return -1;
    }

    memcpy(new_event, data, data_sz);
    // Enqueue the copied event into the concurrent queue for background processing
    g_event_queue.Enqueue(new_event);

    return 0;
}

/** 
 * Creates the process event and debug ring buffer maps. Adds the maps this runner needs to all the per-pip outer maps.
 * */
int SetupMaps(struct sandbox_bpf *skel) {
    // If ebpf is already loaded, we need to reuse the pinned maps. This is something the ebpf helpers will do on load(), but
    // that logic is intertwined with loading the bpf object to the kernel, which is something that already happened and we want to avoid
    if (!g_ebpf_should_force_ebpf_loading && g_ebpf_already_loaded)
    {
        if (ReuseMaps(skel))
        {
            Cleanup(skel);
            return -1;
        }
    }
    else {
        // We need to set the runner PID level as global data for all our bpf programs. This ensures that all pids reported by the sandbox
        // are seen as part of the same pid namespace that the runner is in. The assumption here is that all runners will share the
        // same pid namespace (which should be true since they are all spawned by bxl without a namespace change).
        // We only do this once, when ebpf programs are being loaded. There is no need to reuse this map in the runner code
        // as it is only accessed from kernel side.
        // The alternative would be to communicate the pid of the runner to kernel side, but retrieving a task from a pid (bpf_task_from_pid)
        // is not available for fentry/fexit programs.

        // Retrieve the runner_pid_level map
        int runner_pid_level_fd = bpf_object__find_map_fd_by_name(skel->obj, "runner_pid_level");
        if (runner_pid_level_fd < 0) {
            LogError("finding runner_pid_level in obj file failed\n");
            Cleanup(skel);
            return -1;
        }

        int level = GetCurrentProcessNamespaceLevel();

        if (level < 0) {
            LogError("Failed to get current process namespace level: %s\n", strerror(errno));
            Cleanup(skel);
            return -1;
        }

        // Set it in the global map
        if (bpf_map_update_elem(runner_pid_level_fd, &ZERO, &level, BPF_ANY)){
            LogError("Failed to set current pid namespace level in runner_pid_level map: %s\n", strerror(errno));
            Cleanup(skel);
            return -1;
        }

        // Freeze the map so it can be safely accessed from the kernel side without locks.
        if (bpf_map_freeze(runner_pid_level_fd)) {
            LogError("Failed to freeze runner_pid_level map: %s\n", strerror(errno));
            Cleanup(skel);
            return -1;
        }
    }
    if (BindPerPipMaps(skel))
    {
        Cleanup(skel);
        return -1;
    }

    // Retrieve the pid map
    g_pid_map_fd = bpf_object__find_map_fd_by_name(skel->obj, "pid_map");
    if (g_pid_map_fd < 0) {
        LogError("finding pid_map in obj file failed\n");
        Cleanup(skel);
        return -1;
    }

    // Retrieve the ring buffer multiplier, if any.
    // The multiplier needs to be a power of two and a multiple of the page size. But let's leave that check to managed side. If any of that is not true,
    // the ringbuffer creation will just fail and we'll get a proper error message anyway.
    const char* ringBufferSizeMultiplierStr = getenv(BxlRingBufferSizeMultiplier);
    int ringBufferSizeMultiplier = ringBufferSizeMultiplierStr ? atoi(ringBufferSizeMultiplierStr) : 1;

    g_active_ring_buffer.store(new buildxl::linux::ebpf::EventRingBuffer(g_bxl, &g_root_process_exited, &g_stop, g_event_queue, RingBufferOutOfSpaceCallback, ringBufferSizeMultiplier));

    g_bxl->LogDebug(getpid(), "Creating ring buffer instance with counter %d", g_active_ring_buffer.load()->GetId());
    
    if (g_active_ring_buffer.load()->Initialize())
    {
        Cleanup(skel);
        return -1;
    }

    int ring_buffer_fd = g_active_ring_buffer.load()->GetRingBufferFd();

    // Add the file access ring buffer to the per-pip outer map
    int key = g_runner_pid;
    if (bpf_map_update_elem(g_file_access_per_pip_fd, &key, &ring_buffer_fd, BPF_ANY))
    {
        LogError("Failed to add file access ring buffer to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added file access ring buffer for runner PID %d", key);
    }
    
    LIBBPF_OPTS(bpf_map_create_opts, debug_buffer_options);
    int debug_buffer_fd =  bpf_map_create(BPF_MAP_TYPE_RINGBUF, "debug_ring_buffer", 0, 0, DEBUG_RINGBUFFER_SIZE, &debug_buffer_options);
    if (debug_buffer_fd < 0)
    {
        LogError("Failed to create debug ring buffer: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    g_debug_ring_buffer = ring_buffer__new(debug_buffer_fd, HandleDebugEvents, /* ctx */ NULL, /* opts */ NULL);
    if (!g_debug_ring_buffer) {
        LogError("Failed to create debug ring buffer manager\n");
        Cleanup(skel);
        return -1;
    }

    // Add the debug ring buffer to the per-pip outer map
    if (bpf_map_update_elem(g_debug_buffer_per_pip_fd, &key, &debug_buffer_fd, BPF_ANY))
    {
        LogError("Failed to add debug ring buffer to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added debug ring buffer for runner PID %d", key);
    }

    LIBBPF_OPTS(bpf_map_create_opts, event_cache_options);
    int event_cache_fd =  bpf_map_create(BPF_MAP_TYPE_LRU_HASH, "event_cache", sizeof(struct cache_event_key), sizeof(short), EVENT_CACHE_MAP_SIZE, &event_cache_options);
    if (event_cache_fd < 0)
    {
        LogError("Failed to event cache: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Add the event cache to the per-pip outer map
    if (bpf_map_update_elem(g_event_cache_per_pip_fd, &key, &event_cache_fd, BPF_ANY))
    {
        LogError("Failed to add event cache to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added event cache for runner PID %d", key);
    }

    LIBBPF_OPTS(bpf_map_create_opts, string_cache_options);
    int string_cache_fd =  bpf_map_create(BPF_MAP_TYPE_LRU_HASH, "string_cache", sizeof(char[STRING_CACHE_PATH_MAX]), sizeof(short), STRING_CACHE_MAP_SIZE, &string_cache_options);
    if (string_cache_fd < 0)
    {
        LogError("Failed to create string cache: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Add the string cache to the per-pip outer map
    if (bpf_map_update_elem(g_string_cache_per_pip_fd, &key, &string_cache_fd, BPF_ANY))
    {
        LogError("Failed to add string cache to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added string cache for runner PID %d", key);
    }

    LIBBPF_OPTS(bpf_map_create_opts, neg_dentry_cache_options);
    int neg_dentry_cache_fd = bpf_map_create(BPF_MAP_TYPE_LRU_HASH, "neg_dentry_cache", sizeof(struct neg_dentry_cache_key), sizeof(short), NEG_DENTRY_CACHE_MAP_SIZE, &neg_dentry_cache_options);
    if (neg_dentry_cache_fd < 0)
    {
        LogError("Failed to create negative dentry cache: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Add the negative dentry cache to the per-pip outer map
    if (bpf_map_update_elem(g_neg_dentry_cache_per_pip_fd, &key, &neg_dentry_cache_fd, BPF_ANY))
    {
        LogError("Failed to add negative dentry cache to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added negative dentry cache for runner PID %d", key);
    }

    LIBBPF_OPTS(bpf_map_create_opts, breakaway_processes_options);
    g_breakaway_processes_map_fd =  bpf_map_create(BPF_MAP_TYPE_ARRAY, "breakaway_processes", sizeof(uint32_t), sizeof(breakaway_process), MAX_BREAKAWAY_PROCESSES, &breakaway_processes_options);
    if (g_breakaway_processes_map_fd < 0)
    {
        LogError("Failed to create breakaway process map: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Add the breakaway process map to the per-pip outer map
    if (bpf_map_update_elem(g_breakaway_processes_per_pip_fd, &key, &g_breakaway_processes_map_fd, BPF_ANY))
    {
        LogError("Failed to add breakaway process map to outer map for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {
        g_bxl->LogDebug(getpid(), "Added breakaway process map %d", key);
    }

    // Make sure we add a zeroed stats structure for this pip. It will be populated from kernel side
    pip_stats stats = {0};
    if (bpf_map_update_elem(g_stats_per_pip_map_fd, &key, &stats, BPF_ANY)) {
        LogError("Failed to add stats for runner PID %d: %s\n", key, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    LIBBPF_OPTS(bpf_map_create_opts, last_path_per_cpu_options);
    // The number of entries in the last path per cpu map is set to the number of CPUs
    int max_concurrency = std::thread::hardware_concurrency();
    
    int last_path_per_cpu =  bpf_map_create(BPF_MAP_TYPE_HASH, "last_path_per_cpu", sizeof(__u32), sizeof(char[PATH_MAX]), max_concurrency, &last_path_per_cpu_options);
    if (last_path_per_cpu < 0)
    {
        LogError("Failed to create last path per cpu map: [%d]%s\n", errno, strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Add the last path per cpu map to the per-pip outer map
    if (bpf_map_update_elem(g_last_path_per_pip_fd, &key, &last_path_per_cpu, BPF_ANY))
    {
        LogError("Failed to add last path per cpu map with max entries %d to outer map for runner PID %d: %s\n", max_concurrency, key, strerror(errno));
        Cleanup(skel);
        return -1;
    }
    else
    {   
        g_bxl->LogDebug(getpid(), "Added last path per cpu map %d", key);
    }

    int untracked_scopes = PopulateUntrackedScopesMap(key);
    if (untracked_scopes < 0) {
        Cleanup(skel);
        return -1;
    }

    if (PopulateBreakawayProcessesMap()) {
        Cleanup(skel);
        return -1;
    }

    return 0;
}

// Defensively cleans up all the pinned maps that we have created.
void CleanupPinnedMaps(struct sandbox_bpf *skel) {
    // We don't care about cleaning up the debug ring buffer map, ring buffers should get clean up automatically
    bpf_map* pinned_maps[PINNED_MAPS_SIZE] = {
        skel->maps.pid_map, 
        skel->maps.file_access_per_pip, 
        skel->maps.debug_buffer_per_pip, 
        skel->maps.breakaway_processes_per_pip,
        skel->maps.sandbox_options_per_pip,
        skel->maps.event_cache_per_pip,
        skel->maps.string_cache_per_pip,
        skel->maps.neg_dentry_cache_per_pip,
        skel->maps.stats_per_pip,
        skel->maps.last_path_per_pip,
        skel->maps.untracked_scopes_per_pip
    };

    for (int i = 0 ; i < PINNED_MAPS_SIZE; i++) {
        bpf_map* pinned_map = pinned_maps[i];

        // Retrieve the key size and create a buffer to store it
        __u32 key_size = bpf_map__key_size(pinned_map);
        // use char so alignment is respected
        auto key = new char[key_size];

        int res = bpf_map__get_next_key(pinned_map, NULL, key, key_size);
        while (res != -ENOENT)
        {
            if (bpf_map__delete_elem(pinned_map, key, key_size, /* flags */ 0))
            {
                // We don't really care if the deletion fails, we are doing this defensively anyway.
                // But make sure we don't loop forever
                break;
            }

            res = bpf_map__get_next_key(pinned_map, NULL, key, key_size);
        }

        delete[] key;
    }
}

unsigned int GetMaxConcurrency()
{
    unsigned int max_procs;
    // Check whether max concurrency is set in the designated environment variable. Its presence means that
    // BuildXL is hinting this value to the runner.
    const char *maxConcurrency = getenv(BxlMaxConcurrency);
    if (is_null_or_empty(maxConcurrency))
    {
        // This variable might not be set if the runner is not launched by BuildXL.
        // In this case we try to use the number of physical cores
        max_procs = std::thread::hardware_concurrency();
        // A value of 0 means the number couldn't be retrieved
        if (max_procs == 0) {
            // Just use an arbitrary default in that case
            max_procs = 32;
        }
    }
    else
    {
        max_procs = std::atoi(maxConcurrency);
    }

    return max_procs;
}

// Configures the per-pip maps sizes based on the maximum concurrency.
int ConfigurePerPipMapSizes(struct sandbox_bpf *skel) {

    unsigned int concurrency = GetMaxConcurrency();

    // In this case we are going to load EBPF programs, but we still share the same per-pip maps with an already loaded instance.
    // We cannot resize maps to a different value, so retrieve the existing size and use that.
    if (g_ebpf_already_loaded && g_ebpf_should_force_ebpf_loading)
    {
        // Any per-pip map size is fine, since we use the same size for all of them
        const char* pin_path = bpf_map__get_pin_path(skel->maps.file_access_per_pip);
        if (pin_path == nullptr) {
            LogError("Failed to retrieve pin path for map file_access_per_pip\n");
            return 1;
        }
        int pin_fd = bpf_obj_get(pin_path);
        if (pin_fd < 0) {
            LogError("Failed to get pin fd for map file_access_per_pip: %s\n", strerror(errno));
            return 1;
        }

        struct bpf_map_info map_info;
    	__u32 map_info_len = sizeof(map_info);
	    int err;
    	memset(&map_info, 0, map_info_len);
	    err = bpf_map_get_info_by_fd(pin_fd, &map_info, &map_info_len);
        if (err) {
            LogError("Failed to get map info for file_access_per_pip: %s\n", strerror(errno));
            close(pin_fd);
            return 1;
        }
        
        g_bxl->LogDebug(getpid(), "EBPF was force loaded. Concurrency was originally requested to be '%u', but the existing one '%d' was used", concurrency, map_info.max_entries);

        concurrency = map_info.max_entries;
        close(pin_fd);
    }
    
    bpf_map* per_pip_maps[] = {
        skel->maps.file_access_per_pip, 
        skel->maps.debug_buffer_per_pip, 
        skel->maps.breakaway_processes_per_pip,
        skel->maps.sandbox_options_per_pip,
        skel->maps.event_cache_per_pip,
        skel->maps.string_cache_per_pip,
        skel->maps.neg_dentry_cache_per_pip,
        skel->maps.stats_per_pip,
        skel->maps.last_path_per_pip,
        skel->maps.untracked_scopes_per_pip
    };

    for (int i = 0 ; i < 10; i++) {
        bpf_map* per_pip_map = per_pip_maps[i];

        if (bpf_map__set_max_entries(per_pip_map, concurrency))
        {
            return 1;
        }
    }

    g_bxl->LogDebug(getpid(), "EBPF map sizes set to '%u'", concurrency);

    return 0;
}

void DeletePerPipMaps(sandbox_bpf *skel, pid_t runner_pid) {
    // Remove the pip reference from the outer per-pip maps
    DeletePerPipMap(g_file_access_per_pip_fd, runner_pid, "file access", /* errorOnNotFound */ true);
    DeletePerPipMap(g_debug_buffer_per_pip_fd, runner_pid, "debug buffer", /* errorOnNotFound */ true);
    DeletePerPipMap(g_event_cache_per_pip_fd, runner_pid, "event cache", /* errorOnNotFound */ true);
    DeletePerPipMap(g_string_cache_per_pip_fd, runner_pid, "string cache", /* errorOnNotFound */ true);
    DeletePerPipMap(g_neg_dentry_cache_per_pip_fd, runner_pid, "negative dentry cache", /* errorOnNotFound */ true);
    DeletePerPipMap(g_breakaway_processes_per_pip_fd, runner_pid, "breakaway processes", /* errorOnNotFound */ true);
    DeletePerPipMap(g_sandbox_options_per_pip_map_fd, runner_pid, "sandbox options", /* errorOnNotFound */ true);
    DeletePerPipMap(g_stats_per_pip_map_fd, runner_pid, "stats", /* errorOnNotFound */ true);
    DeletePerPipMap(g_last_path_per_pip_fd, runner_pid, "last path", /* errorOnNotFound */ true);
    // The inner map might not be there if there are no untracked scopes
    DeletePerPipMap(g_untracked_scopes_per_pip, runner_pid, "untracked scopes", /* errorOnNotFound */ false);
}

int Start(sandbox_bpf *skel, char **argv) {
    auto start = std::chrono::high_resolution_clock::now();
    
    g_ebpf_already_loaded = IsEbpfAlreadyLoaded();
    g_ebpf_should_force_ebpf_loading = ShouldForceEBPFLoading();
    
    int err = 0;

    // If our EBPF programs are not loaded, we only want to do this once
    // since this is time consuming and we are on a hot path.
    // The general execution model is such that one 'daemon' is expected to be launched and remain active for the 
    // whole duration of a build. The daemon is just a regular sandboxed process, and will load EBPF for the rest of the build.
    // Subsequent pips (wrapped in this same runner) will just find EBPF loaded and will just reuse the same instance.
    // But observe that if e.g. a unit test that needs EBPF is ran outside of BuildXL, that should still work because each
    // runner instance is capable of loading EBPF if that's not already loaded.
    if (g_ebpf_should_force_ebpf_loading || !g_ebpf_already_loaded)
    {
        // Check whether the bpf filesystem is mounted. In some distros (e.g. WSL), it might not be mounted by default.
        // This runner should have enough capabilities set already to mount the bpf filesystem if needed.
        if (!EnsureBpfFileSystemMounted()) {
            Cleanup(skel);
            return -1;
        }

        g_bxl->LogDebug(getpid(), "Loading EBPF programs");

        // Configure the per-pip maps sizes based on the maximum concurrency
        if (ConfigurePerPipMapSizes(skel))
        {
            LogError("Failed to configure per-pip map sizes\n");
            Cleanup(skel);
            return -1;
        }

        // Before loading, check for stale pinned maps from a previous engine version.
        // If any pinned map has incompatible parameters (e.g., struct size changed), unlink it
        // so libbpf can create a fresh one instead of failing with "parameter mismatch".
        if (UnpinStaleMaps(skel)) {
            LogError("Failed to unpin stale maps\n");
            Cleanup(skel);
            return -1;
        }

        // Select the appropriate sleepable exec capture path based on the active LSM list.
        if (SetExecAutoLoad(skel) != 0) {
            Cleanup(skel);
            return -1;
        }

        err = sandbox_bpf::load(skel);
        if (err)
        {
            LogError("Failed to load BPF skeleton\n");
            Cleanup(skel);
            return -err;
        }

        /* Attach tracepoint handler */
        err = sandbox_bpf::attach(skel);
        if (err) {
            LogError("Failed to attach BPF skeleton\n");
            Cleanup(skel);
            return -err;
        }

        // Being defensive: we just loaded EBPF, so make sure
        // pinned maps are clean (which could have been left with data from
        // some unhandled/unclean exit).
        // If we are in a forced loading scenario, we don't want to clean up the pinned maps since this is likely a test running as part of a build
        if (!g_ebpf_already_loaded)
        {
            CleanupPinnedMaps(skel);
        }
    }
    else {
        g_bxl->LogDebug(getpid(), "EBPF programs already loaded");
    }

    if (signal(SIGINT, SigIntHandler) == SIG_ERR || signal(SIGTERM, SigIntHandler) == SIG_ERR || signal(SIGQUIT, SigIntHandler) == SIG_ERR) {
        LogError("Failed to set signal handler with error: %s\n", strerror(errno));
        Cleanup(skel);
        return -err;
    }

    // Create the maps needed by the runner
    if(SetupMaps(skel))
    {
        // Errors are logged already
        Cleanup(skel);
        return -1;
    }

    // Initialize the semaphore that signals that the root pid has been populated
    if(sem_init(&g_root_process_populated_semaphore, /* pshared */ 0, /* initial value */ 0) == -1) {
        LogError("Failed to initialize root pid semaphore with error %s\n", strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Start child thread that waits for the  process tree to exit
    pthread_t waitForProcessTreeExitThread;
    if (pthread_create(&waitForProcessTreeExitThread, NULL, WaitForProcessTreeToExit, (void *)argv) != 0) {
        LogError("Process exit monitoring thread failed to start %s\n", strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // Child thread listening for debug events
    pthread_t debug_message_thread;
    if (pthread_create(&debug_message_thread, NULL, PollDebugBuffer, NULL) != 0) {
        LogError("Debug message thread failed to start %s\n", strerror(errno));
        Cleanup(skel);
        return -1;
    }

    // This thread waits on `g_event_queue` which receives events from the file access and debug ring buffers
    // written to by eBPF programs..
    // It is responsible for processing those events and sending them to the managed side.
    if (pthread_create(&g_event_queue_thread, NULL, HandleEventQueue, NULL) != 0) {
        LogError("Event queue message thread failed to start %s\n", strerror(errno));
        Cleanup(skel);
        return -1;
    }

    auto end = std::chrono::high_resolution_clock::now();
    auto duration = std::chrono::duration_cast<std::chrono::milliseconds>(end - start);
    g_bxl->LogDebug(getpid(), "Sandbox load time: %d ms", duration.count());

    // TODO: [pgunasekara] this shouldn't be necessary to do, figure out why TMPDIR is missing
    // If the TMPDIR environment variable is not set, but TMP is set, then set TMPDIR to TMP
    if (getenv("TMPDIR") == nullptr && getenv("TMP") != nullptr) {
        setenv("TMPDIR", getenv("TMP"), 1);
    }

    // If there are configured processes that will break away from the sandbox, expose
    // an environment variable with the path to the reporter.
    // This is the way the AugmentedManifestReporter (the API to directly talk to the sandbox
    // internal tools can use) can actually interact with the manifest
    // Keep in sync with C# side
    if (!(g_bxl->GetFileAccessManifest()->GetBreakawayChildProcesses().empty()))
    {
        int l;
        // CODESYNC: Keep variable name in sync with the C# side
        setenv(
            "BUILDXL_AUGMENTED_MANIFEST_PATH",
            g_bxl->GetFileAccessManifest()->GetReportsPath(&l), 
            /* replace */ 1);
    }

    ReadPipOomScoreAdjustmentOffset();

    // Start root process
    int res = RunRootProcess(argv[1], &argv[1], environ);
    if (res != 0) {
        LogError("Failed to start root process\n");
        Cleanup(skel);
        return -1;
    }

    g_bxl->LogDebug(getpid(), "Activating the ring buffer for runner PID %d", g_runner_pid);
    if (g_active_ring_buffer.load()->NotifyActivated())
    {
        Cleanup(skel);
        return -1;
    }

    // Wait for the process tree exit thread to finish
    pthread_join(waitForProcessTreeExitThread, NULL);

    // ** Do not send any log messages after this point, managed side may start the tear down and the FIFO might be gone **

    // Here the assumption is that after the whole process tree has exited, no new overflow notifications will be sent (since no new events should be emitted).
    // So we shouldn't hit a race where the active ring buffer is being swapped while we are trying to deactivate/complete it.
    // After the process tree has exited, we can safely terminate the active buffer, there shouldn't be any more events to process.
    g_active_ring_buffer.load()->Terminate();

    FlushDebugRingBufferEvents();
    
    // Notify the event queue thread to stop processing events and wait for it to finish
    g_event_queue.Enqueue(POISON_PILL);
    pthread_join(g_event_queue_thread, NULL);

    delete g_active_ring_buffer.load();
    
    // Not particularly necessary, but let's do due diligence.
    // If we never saw the root process exit event, the handler will emit it on the destructor. But in theory it should
    // not be possible to reach this point without the root process exiting.
    delete g_syscallHandler;

    // At this point all the process tree should have exited, and the event queue thread should have processed all the events.
    // Let's remove the entries from the per-pip maps that we have created for this pip.
    DeletePerPipMaps(skel, g_runner_pid);

    Cleanup(skel);

    return g_exit_code;
}

int SetAutoLoad(struct sandbox_bpf *skel) {
    // Get the Linux kernel major, minor, and patch version numbers.
    struct utsname uts;
    if (uname(&uts) < 0) {
        LogError("Failed to get kernel version: %s\n", strerror(errno));
        return -1;
    }

    char *ptr = uts.release;
    int versions[3] = {0};
    for (int i = 0; i < 3 && ptr != NULL;) {
        if (isdigit(*ptr) != 0) {
            versions[i] = strtol(ptr, &ptr, 10);
            i++;
        }
        else {
            ptr++;
        }
    }

    int currentVersion = KERNEL_VERSION(versions[0], versions[1], versions[2]);

    if (currentVersion < KERNEL_VERSION(7, 0, 0)) {
        bpf_program__set_autoload(skel->progs.step_into_exit, true);
        bpf_program__set_autoload(skel->progs.do_mkdirat_exit, true);
        bpf_program__set_autoload(skel->progs.do_rmdir_exit, true);
        bpf_program__set_autoload(skel->progs.path_parentat, true);
    }
    else {
        bpf_program__set_autoload(skel->progs.lookup_fast_exit, true);
        bpf_program__set_autoload(skel->progs.path_init_entry, true);
        bpf_program__set_autoload(skel->progs.step_into_slowpath_entry, true);
        bpf_program__set_autoload(skel->progs.filename_mkdirat_exit, true);
        bpf_program__set_autoload(skel->progs.filename_rmdir_exit, true);
        bpf_program__set_autoload(skel->progs.filename_parentat_exit, true);
    }

    return 0;
}

// Main function for the sandbox runner.
int main(int argc, char **argv) {
    struct sandbox_bpf *skel;

    // Initialize the BxlObserver
    // We want to do this before we initialize libbpf because we want to redirect
    // libbpf messages to BxlObserver.
    g_bxl = BxlObserver::GetInstance();
    g_bxl->Init();
    g_runner_pid = getpid();

    /* Set up libbpf errors and debug info callback */
    libbpf_set_print(LibBpfPrintFn);

    /* Open load and verify BPF application */
    skel = sandbox_bpf::open();
    if (!skel) {
        LogError("Failed to open BPF skeleton\n");
        return 1;
    }

    // Autoload must be set after calling open and before loading the BPF skeleton.
    if (SetAutoLoad(skel) != 0) {
        LogError("Failed to set auto load for BPF programs\n");
        Cleanup(skel);
        return 1;
    }

    return Start(skel, argv);
}