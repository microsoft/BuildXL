// Copyright (c) Microsoft Corporation
// SPDX-License-Identifier: GPL-2.0 OR MIT

/**
 * vmlinux.h should always be the first include
 */
#include "vmlinux.h"

#include "bpf/bpf_core_read.h"
#include "bpf/bpf_helpers.h"
#include "bpf/bpf_tracing.h"
#include "ebpfcommon.h"
#include "ebpfutilities.h"
#include "eventcache.h"
#include "stringcache.h"
#include "kernelfunctions.h"

char LICENSE[] SEC("license") = "Dual MIT/GPL";

void bpf_rcu_read_lock(void) __ksym;
void bpf_rcu_read_unlock(void) __ksym;

/**
 * Non-owning view of the task-local buffers passed from capture_exec_arguments to execve_common.
 * The capture helper owns their lifetime; temp holds the resolved executable path first, then
 * argument-copy scratch if arguments are needed.
 */
struct exec_arguments {
    char *filename;
    char *args;
    char *temp;
};

/**
 * wake_up_new_task() - Hook for clone syscall on wake_up_new_task.
 *
 * We need to make sure we report the clone before the child process starts to avoid some race conditions:
 * - We need to guarantee that we see the process creation arriving as a report line before
 *   any other access report coming from the child (the process creation reported from the parent may non deterministically arrive later than reports from the child).
 *   If reports from the child arrive before the process start report, we won't know which executable to assign those reports to, and for example, allow list entries
 *   that operate on the exec name won't kick in.
 * - We need to make sure process creation is reported before the parent process is terminated. Otherwise, the active process count on managed side reaches 0, and we maybe haven't
 *   seen the child process creation report yet. In this case we'll send an EOM sentinel to the FIFO that we want to arrive *after* the process creation report, so we can actually be
 *   sure whether we can tear down the FIFO (if we reported on the child only, we could detect that the parent process is not alive anymore and send the sentinel only to get the process
 *   start report - reported by the child - after we decided that no more messages should arrive).
 * wake_up_new_task is called when a new task is about to be scheduled for execution. At this point the pid is already known and we know the new process/thread hasn't
 * started yet. At the same time, if the parent process decides to exit right after this, it still hasn't done so.
 */
SEC("fentry/wake_up_new_task")
int BPF_PROG(LOADING_WITNESS, struct task_struct *new_task)
{
    struct task_struct *current_task = (struct task_struct *)bpf_get_current_task();
    pid_t current_tgid = BPF_CORE_READ(current_task, tgid);
    pid_t new_tgid = BPF_CORE_READ(new_task, tgid);

    // We don't care about new threads, just about new processes.
    // Same thread group as the current task means this is just a new thread
    if (current_tgid == new_tgid)
    {
        return 0;
    }

    pid_t current_pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!(is_valid_pid(current_pid, &runner_pid))) {
        return 0;
    }

    pid_t new_pid = bpf_get_ns_pid(new_task);

    // If not monitoring child processes, 
    // then skip reporting and skip adding this PID to the pid_map
    if (!monitor_process(new_pid, runner_pid)) {
        // report_ring_buffer_error(runner_pid, "[INFO]: Not monitoring child processes");
        return 0;
    }

    // Add the child that is about to be woken up to the set of processes we care about
    // Observe the pip id is the same as its parent process, since this is running in the context of the same pip
    if (bpf_map_update_elem(&pid_map, &new_pid, &runner_pid, BPF_ANY))
    {
        report_ring_buffer_error(runner_pid, "[ERROR]: Could not update pid_map to add new pid");
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }

    unsigned int path_length = get_task_exec_path(new_task, temp_path) & (PATH_MAX - 1);
    if (path_length <= 0) {
        return 0;
    }

    // We don't want to cache clones, send unconditionally
    submit_file_access(
        runner_pid,
        kClone, 
        KERNEL_FUNCTION(wake_up_new_task), 
        // exec path coming from kernel internals, so we don't need to fully resolve it
        noResolve,
        current_pid, 
        new_pid, 
        // The path associated to the executable of a new task is always a regular file
        /* mode */ S_IFREG, 
        /* error */ 0, 
        temp_path, 
        path_length);

    return 0;
}

/**
 * Preserves the resolved executable path and captures argv in task-local storage.
 * Returns the argument length, zero for capture limits, or a negative value after reporting an error.
 */
__attribute__((always_inline)) static inline int capture_needed_exec_arguments(struct exec_arguments *captured, char *const *argv, pid_t runner_pid) {
    // Preserve the resolved path before reusing temp for faulting reads.
    int copied_path_length = bpf_probe_read_kernel_str(captured->filename, PATH_MAX, captured->temp);
    if (copied_path_length <= 0 || copied_path_length >= PATH_MAX) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not preserve resolved exec path.");
        return -1;
    }

    struct task_struct *task = bpf_get_current_task_btf();
    captured->args = bpf_task_storage_get(&exec_arguments_storage, task, 0, BPF_LOCAL_STORAGE_GET_F_CREATE);
    if (!captured->args) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not allocate task-local exec argument storage.");
        return -1;
    }

    int args_length = argv_to_string(argv, captured->args, captured->temp);
    if (args_length < 0) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not capture exec arguments with fault handling.");
    }
    return args_length;
}

/**
 * execve_common() - Common code for execve and execveat syscalls.
 */
__attribute__((always_inline)) static inline int execve_common(pid_t pid, enum kernel_function syscall, int fd, struct exec_arguments *captured, char *const *argv, pid_t runner_pid) {
    const char *filename = captured->filename;

    char *exe_path = captured->temp;
    int path_length;
    if (syscall == KERNEL_FUNCTION(execve)) {
        path_length = bpf_probe_read_kernel_str(exe_path, PATH_MAX, filename);
    } else {
        // Protect the execveat kernel path walk, but release RCU before callbacks: Linux 6.6 checks
        // callback exits for outstanding RCU locks, even when the caller would release them.
        bpf_rcu_read_lock();
        path_length = fd_string_to_string(exe_path, fd, filename, /* user_strings */ false);
        bpf_rcu_read_unlock();
    }

    if (path_length <= 0 || path_length >= PATH_MAX || exe_path[0] == '\0') {
        return 0;
    }

    // The exe path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(exe_path, path_length);
    if (path_length <= 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }
    path_length &= PATH_MAX - 1;

    struct sandbox_options *options = bpf_map_lookup_elem(&sandbox_options_per_pip, &runner_pid);
    if (!options) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not retrieve sandbox options for exec.");
        return 0;
    }
    bool has_breakaway_rules = options->has_breakaway_rules;
    bool report_process_args = options->report_process_args;

    // Name-only rules can permit breakaway; matching argument-constrained rules indicate that capture is needed.
    exec_event_metadata event_with_metadata = {0};
    event_with_metadata.exe_path_len = path_length;
    event_with_metadata.exe_path = exe_path;
    // Arguments are not set yet, so this call only matches executable image names.
    if (has_breakaway_rules && process_needs_breakaway(&event_with_metadata, runner_pid) != 0) {
        report_breakaway_map_not_found(runner_pid);
        return 0;
    }

    // If at least one rule already determined that the process needs breakaway, no need to check arguments.
    // Otherwise, at least one rule requiring uncaptured arguments means we need argument capturing.
    bool needs_args_for_breakaway = event_with_metadata.requires_uncaptured_args && !event_with_metadata.needs_breakaway;
    char *args = captured->filename;
    int args_length = 1;
    // We might need to capture arguments because either the sandbox has argument-constrained breakaway rules or the user requested argument reporting.
    if (report_process_args || needs_args_for_breakaway) {
        args_length = capture_needed_exec_arguments(captured, argv, runner_pid);
        if (args_length < 0) {
            return 0;
        }
        exe_path = captured->filename;
        event_with_metadata.exe_path = exe_path;
        args = captured->args;

        event_with_metadata.args = args;
        event_with_metadata.args_len = args_length > 0 && args_length < PATH_MAX ? args_length : 0;
        if (needs_args_for_breakaway) {
            // A breakaway rule matches the image name; now check whether its argument constraint also matches.
            if (process_needs_breakaway(&event_with_metadata, runner_pid) != 0) {
                report_breakaway_map_not_found(runner_pid);
                return 0;
            }
            if (!event_with_metadata.needs_breakaway && event_with_metadata.requires_uncaptured_args) {
                // TODO: Consider making this a warning after customers are updated to opt into the lage-server breakaway rule.
                report_ring_buffer_info(runner_pid, "Argument capture limit exceeded (4096-byte buffer or 128 arguments); argument-constrained breakaway was not permitted. Process remains sandboxed.");
            }
        }
        if (!report_process_args) {
            args = captured->temp;
            args[0] = '\0';
            args_length = 1;
        }
    } else {
        // filename is no longer needed; use it for the empty arguments field.
        args[0] = '\0';
    }

    if (args_length <= 0 || args_length >= PATH_MAX) {
        // Keep exec reporting well formed, without presenting truncated arguments as complete.
        args[0] = '\0';
        args_length = 1;
    }

    // There seems to be a quirk in the verifier, where without this bogus declaration
    // it will complain with a 'Dynptr has to be an uninitialized dynptr' (corresponding to the 
    // dynptr that the reserve macro below will declare). Root cause is unclear. The pocket theory is that without this declaration 
    // on the stack there is some sort of compiler optimization that either manages to remove the dynptr
    // from the stack, or just make the verifier confused. Not any declaration seems to work, and a struct pointing to some
    // of the arguments seems necessary to make it work.
    struct path dummy_path = {.dentry = (struct dentry*)filename};

    // We don't want to cache execs, send unconditionally
    submit_exec(
        runner_pid,
        syscall,
        pid,
        exe_path,
        path_length,
        args,
        args_length);

    if (event_with_metadata.needs_breakaway) {
        // We need to breakaway, so we need to add the pid to the breakaway pids map
        bpf_map_update_elem(&breakaway_pids, &pid, &pid, BPF_ANY);
    }
    return 0;
}

/**
 * capture_exec_arguments() - Captures the exec filename and arguments from a sleepable exec hook.
 *
 * Uses task-local buffers for faulting user-memory reads, capturing arguments only when reporting
 * or a matching breakaway rule needs them. Releases the buffers before returning.
 */
__attribute__((always_inline)) static inline int capture_exec_arguments(enum kernel_function syscall, int fd, const char *filename, char *const *argv) {
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // A failed prior exec attempt must not leave a breakaway decision for this one.
    bpf_map_delete_elem(&breakaway_pids, &pid);

    // Preserve the first-exec handling when child-process monitoring is disabled.
    if (!monitor_process(pid, runner_pid)) {
        bpf_map_delete_elem(&pid_map, &pid);
        return 0;
    }

    struct task_struct *task = bpf_get_current_task_btf();
    struct exec_arguments captured = {
        .filename = bpf_task_storage_get(&exec_filename_storage, task, 0, BPF_LOCAL_STORAGE_GET_F_CREATE),
        .temp = bpf_task_storage_get(&exec_temp_storage, task, 0, BPF_LOCAL_STORAGE_GET_F_CREATE),
    };
    if (!captured.filename || !captured.temp) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not allocate task-local exec argument storage.");
        goto cleanup;
    }

    int path_length = copy_user_string_sleepable(filename, captured.filename);
    if (path_length <= 0 || path_length >= PATH_MAX) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not capture exec filename.");
        goto cleanup;
    }

    execve_common(pid, syscall, fd, &captured, argv, runner_pid);

cleanup:
    bpf_task_storage_delete(&exec_temp_storage, task);
    bpf_task_storage_delete(&exec_arguments_storage, task);
    bpf_task_storage_delete(&exec_filename_storage, task);
    return 0;
}

/**
 * Syscall wrappers take pt_regs, not the user syscall arguments directly.
 * Sleepable fentry hooks allow bpf_copy_from_user to handle page faults during argument capture.
 * The loader enables both execve_enter and execveat_enter only when BPF LSM is inactive;
 * when BPF LSM is active, it enables bprm_creds_for_exec_enter instead.
 */
SEC("?fentry.s/__x64_sys_execve")
int BPF_PROG(execve_enter, const struct pt_regs *regs) {
    return capture_exec_arguments(
        /* syscall */ KERNEL_FUNCTION(execve),
        /* fd */ AT_FDCWD,
        /* filename */ (const char *)PT_REGS_PARM1_CORE_SYSCALL(regs),
        /* argv */ (char *const *)PT_REGS_PARM2_CORE_SYSCALL(regs));
}

/**
 * Captures execveat arguments alongside execve_enter only when BPF LSM is inactive.
 * When BPF LSM is active, the loader disables both syscall hooks in favor of bprm_creds_for_exec_enter.
 */
SEC("?fentry.s/__x64_sys_execveat")
int BPF_PROG(execveat_enter, const struct pt_regs *regs) {
    return capture_exec_arguments(
        /* syscall */ KERNEL_FUNCTION(execveat),
        /* fd */ (int)PT_REGS_PARM1_CORE_SYSCALL(regs),
        /* filename */ (const char *)PT_REGS_PARM2_CORE_SYSCALL(regs),
        /* argv */ (char *const *)PT_REGS_PARM3_CORE_SYSCALL(regs));
}

/**
 * Captures arguments before exec replaces the user address space, without requiring sleepable syscall tracing.
 * The original syscall registers remain available even though the kernel has already copied argv.
 * Exec attempts rejected before this hook are not reported; they cannot produce a successful breakaway.
 * The loader enables this hook only when BPF LSM is active, disabling execve_enter and execveat_enter.
 * Otherwise, it enables both syscall hooks and leaves this hook disabled.
 */
SEC("?lsm.s/bprm_creds_for_exec")
int BPF_PROG(bprm_creds_for_exec_enter, struct linux_binprm *bprm, int ret) {
    // ret is the previous BPF LSM program's result, not execve's return value.
    // A nonzero result has already rejected exec: skip capture and preserve that rejection.
    if (ret != 0) {
        return ret;
    }

    // Identify the syscall before the more expensive namespace PID resolution and pid_map lookup.
    // Intentionally leave is_valid_pid to capture_exec_arguments rather than duplicate that check here.
    struct task_struct *task = bpf_get_current_task_btf();
    const struct pt_regs *regs = (const struct pt_regs *)bpf_task_pt_regs(task);
    unsigned long syscall = BPF_CORE_READ(regs, orig_ax);
    // Ignore kernel_execve and other callers without the supported userspace syscall layout.
    if (syscall == __NR_execve) {
        capture_exec_arguments(
            KERNEL_FUNCTION(execve),
            AT_FDCWD,
            (const char *)PT_REGS_PARM1_CORE_SYSCALL(regs),
            (char *const *)PT_REGS_PARM2_CORE_SYSCALL(regs));
    } else if (syscall == __NR_execveat) {
        capture_exec_arguments(
            KERNEL_FUNCTION(execveat),
            (int)PT_REGS_PARM1_CORE_SYSCALL(regs),
            (const char *)PT_REGS_PARM2_CORE_SYSCALL(regs),
            (char *const *)PT_REGS_PARM3_CORE_SYSCALL(regs));
    }

    return ret;
}

/**
 * security_bprm_committed_creds_enter() - Security hook for execve syscall on security_bprm_committed_creds.
 *
 * By the time this function is called, the execve syscall is successful.
 * There's no need to observe the exit value because we already know it's going to proceed with the exec.
 */
SEC("fentry/security_bprm_committed_creds")
int BPF_PROG(bprm_execve_enter, struct linux_binprm *bprm) {
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // This is the point of no return for the execve syscall.
    // If this pid is marked for breakaway, we need to remove it from the breakaway pids map
    // And report it as a breakaway process to the user side.
    // We only need to send a breakaway report instead of an exec report because
    // the execve syscall was already reported by the selected sleepable exec hook.
    int *result = bpf_map_lookup_elem(&breakaway_pids, &pid);

    if (result) {
        // We need to breakaway, so we will remove the pid from the pid map to ignore future file accesses
        bpf_map_delete_elem(&breakaway_pids, &pid);
        bpf_map_delete_elem(&pid_map, &pid);

        char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
        if (!temp_path)
        {
            return 0;
        }
        unsigned int path_length = bpf_core_read_str(temp_path, PATH_MAX, bprm->filename) & (PATH_MAX - 1);

        //We don't want to cache breakaway events
        submit_file_access(
            runner_pid,
            kBreakAway,
            KERNEL_FUNCTION(security_bprm_committed_creds),
            // path coming from kernel internals, so we don't need to fully resolve it
            noResolve,
            pid,
            /* child_pid */ 0,
            /* mode */ 0,
            /* error */ 0,
            temp_path,
            path_length);
    }

    return 0;
}

/**
 * taskstats_exit() - This function is called on the task's
 * exit path.
 *
 * Called by both syscall exit() and exit_group(). This call happens before releasing the mm
 * structure on the task, which we still need to inspect in order to get the path of
 * the executing process.
 */
SEC("fentry/taskstats_exit")
int BPF_PROG(taskstats_exit, struct task_struct *tsk, int group_dead)
{
    // We only care about reporting an exit when the thread group is determined to be dead
    if (!group_dead)
    {
        return 0;
    }

    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }

    unsigned int path_length = get_task_exec_path(tsk, temp_path) & (PATH_MAX - 1);
    if (path_length <= 0) {
        return 0;
    }

    submit_file_access(
        runner_pid,
        kExit,
        KERNEL_FUNCTION(exit),
        // path coming from kernel internals, so we don't need to fully resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ S_IFREG,
        /* error */ 0,
        temp_path,
        path_length);

    return 0;
}

/**
 * security_path_rename() - Security hook for rename syscall.
 *
 * Rename can be a directory or a path that the user side will determine based
 * on the returned mode.
 */
SEC("fentry/security_path_rename")
int BPF_PROG(security_path_rename_enter, const struct path *old_dir, struct dentry *old_dentry,
    const struct path *new_dir, struct dentry *new_dentry, unsigned int flags)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    struct path old_path = {.dentry = old_dentry, .mnt = BPF_CORE_READ(old_dir, mnt)};
    struct path new_path = {.dentry = new_dentry, .mnt = BPF_CORE_READ(new_dir, mnt)};

    // Observe that here we use kRenameSource and kRenameTarget to distinguish the two paths in the event cache. These operation types
    // have no consumers outside of the event cache logic, and we send a single kRename event to the user side with both paths.
    // This is to avoid a case where e.g. rename(A, B) is called followed by rename(B, A). If we used kRename for both paths, the second call would not be reported 
    // and we would miss the fact that A was written by the second rename.
    if (!should_send_path(runner_pid, kRenameSource, &old_path) && !should_send_path(runner_pid, kRenameTarget, &new_path)) {
        return 0;
    }

    char* src_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!src_path)
    {
        return 0;
    }
    unsigned int src_path_length = deref_path_info(src_path, old_dentry, old_dir->mnt) & (PATH_MAX - 1);

    char* dst_path = bpf_map_lookup_elem(&tmp_paths, &ONE);
    if (!dst_path)
    {
        return 0;
    }
    unsigned int dst_path_length = deref_path_info(dst_path, new_dentry, new_dir->mnt) & (PATH_MAX - 1);

    if (src_path_length <= 0 || src_path_length >= PATH_MAX || dst_path_length <= 0 || dst_path_length >= PATH_MAX) {
        return 0;
    }

    // See the comment in execve_common() for why we need this bogus declaration
    struct path dummy_path = {.dentry = old_dir->dentry};

    submit_file_access_double(
        runner_pid,
        kRename,
        KERNEL_FUNCTION(security_path_rename),
        pid,
        // New file/directory doesn't exist yet, so we get the mode from old_dentry
        /* mode */ get_mode(old_dentry),
        src_path,
        src_path_length,
        dst_path,
        dst_path_length
    );

	return 0;
}

__attribute__((always_inline)) static inline int mkdirat_exit_common(
    int dfd,
    struct filename *name,
    int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // We only care about the successful case. The unsuccesful one results in a probe,
    // which will be tracked by lookupat
    if (ret != 0)
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    int path_length = fd_filename_to_string(temp_path, dfd, name) & (PATH_MAX - 1);
   
    // The path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    // We don't want to cache mkdir as we need every successful operation on managed side
    submit_file_access(
        runner_pid,
        kCreate,
        KERNEL_FUNCTION(do_mkdirat),
        // mkdir path coming from user side, it may contain symlinks that need to be resolved
        fullyResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ S_IFDIR,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

// Linux 7.0 renamed do_mkdirat to filename_mkdirat. Autoload is selected on user side
// based on the running kernel version.
SEC("?fexit/do_mkdirat")
int BPF_PROG(do_mkdirat_exit, int dfd, struct filename *name, umode_t mode, int ret)
{
    return mkdirat_exit_common(dfd, name, ret);
}

SEC("?fexit/filename_mkdirat")
int BPF_PROG(filename_mkdirat_exit, int dfd, struct filename *name, umode_t mode, int ret)
{
    return mkdirat_exit_common(dfd, name, ret);
}

__attribute__((always_inline)) static inline int rmdir_exit_common(
    int dfd,
    struct filename *name,
    int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // We only care about the successful case. The unsuccesful one results in a probe,
    // which will be tracked by lookupat
    if (ret != 0)
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    int path_length = fd_filename_to_string(temp_path, dfd, name) & (PATH_MAX - 1);
    
    // The path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    // We don't want to cache rmdir as we need every successful operation on managed side
    submit_file_access(
        runner_pid,
        kUnlink,
        KERNEL_FUNCTION(do_rmdir),
        // rmdir path coming from user side, it may contain symlinks that need to be resolved
        fullyResolve,
        pid,
        /* child_pid */ 0,
        // if the call was successful, the directory is gone, so getting the mode will give us back
        // a 0, and it won't reflect that this pertained to a directory. Hardcode a regular directory
        // value in that case
        /* mode */ S_IFDIR,
        /* error */ ret,
        temp_path,
        path_length
    );

    return 0;
}

// Linux 7.0 renamed do_rmdir to filename_rmdir. Autoload is selected on user side
// based on the running kernel version.
SEC("?fexit/do_rmdir")
int BPF_PROG(do_rmdir_exit, int dfd, struct filename *name, int ret)
{
    return rmdir_exit_common(dfd, name, ret);
}

SEC("?fexit/filename_rmdir")
int BPF_PROG(filename_rmdir_exit, int dfd, struct filename *name, int ret)
{
    return rmdir_exit_common(dfd, name, ret);
}

/**
 * security_path_unlink_entry() - Security Hook for unlink syscall.
 */
SEC("fentry/security_path_unlink")
int BPF_PROG(security_path_unlink_enter, const struct path *dir, struct dentry *dentry)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // If what's being removed is not a file, we don't need to report anything
    mode_t mode = get_mode(dentry);
    if (is_non_file(mode))
    {
        return 0;
    }

    struct path path = {.dentry = dentry, .mnt = BPF_CORE_READ(dir, mnt)};

    if (!should_send_path(runner_pid, kGenericWrite, &path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = deref_path_info(temp_path, dentry, dir->mnt) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(security_path_unlink),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

	return 0;
}

/**
 * security_path_link_entry() - Security hook for creating links.
 */
SEC("fentry/security_path_link")
int BPF_PROG(security_path_link_entry, struct dentry *old_dentry, const struct path *new_dir,
		       struct dentry *new_dentry)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    const unsigned char *new_name = BPF_CORE_READ(new_dentry, d_name.name);
    char* src_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    char* dst_path = bpf_map_lookup_elem(&tmp_paths, &ONE);
    if (!new_name || !src_path || !dst_path) {
        return 0;
    }

    // As in other handlers, drop the event if the destination path cannot be resolved.
    unsigned int dst_path_length = path_to_string(dst_path, new_dir);
    if (dst_path_length <= 1 || dst_path_length >= PATH_MAX) {
        return 0;
    }
    dst_path_length = combine_paths(dst_path, (const char *)new_name);
    if (dst_path_length <= 1 || dst_path_length >= PATH_MAX) {
        return 0;
    }

    // A source inode with no links is an anonymous O_TMPFILE (or an already deleted file, which linkat rejects).
    // Its dentry only has a synthetic name such as '#<inode>', so there is no named source file to report as read.
    // Report only the destination, as a newly created file. Deduplicate it with the link-specific destination key used
    // below, so earlier ordinary writes to the path do not suppress it.
    struct path new_path = {.dentry = new_dentry, .mnt = BPF_CORE_READ(new_dir, mnt)};
    bool anonymous_source = BPF_CORE_READ(old_dentry, d_inode, i_nlink) == 0;
    if (anonymous_source)
    {
        if (!should_send_path(runner_pid, kLinkTarget, &new_path)) {
            return 0;
        }

        // Keep the mask visible to the verifier despite the preceding path validation.
        barrier_var(dst_path_length);
        submit_file_access(
            runner_pid,
            kCreate,
            KERNEL_FUNCTION(security_path_link),
            // A path coming from a dentry is always fully resolved
            noResolve,
            pid,
            /* child_pid */ 0,
            /* mode */ get_mode(old_dentry),
            /* error */ 0,
            dst_path,
            dst_path_length & (PATH_MAX - 1));
        return 0;
    }

    // linkat rejects cross-mount links before this hook, so both paths share this mount.
    struct path old_path = {.dentry = old_dentry, .mnt = BPF_CORE_READ(new_dir, mnt)};

    // As in other handlers, drop the event if the source path cannot be resolved.
    unsigned int src_path_length = path_to_string(src_path, &old_path);
    if (src_path_length <= 1 || src_path_length >= PATH_MAX) {
        return 0;
    }

    // As with rename, use link-specific cache keys so earlier reads or writes of either path do not suppress the link.
    // Drop the event only when both endpoints were already reported, so linking the same destination from a different
    // source still reports the new source read.
    bool send_source = should_send_path(runner_pid, kLinkSource, &old_path);
    bool send_destination = should_send_path(runner_pid, kLinkTarget, &new_path);
    if (!send_source && !send_destination) {
        return 0;
    }

    // Keep the masks visible to the verifier despite the preceding path validation.
    barrier_var(src_path_length);
    barrier_var(dst_path_length);
    submit_file_access_double(
        runner_pid,
        kLink,
        KERNEL_FUNCTION(security_path_link),
        pid,
        /* mode */ get_mode(old_dentry),
        src_path,
        src_path_length & (PATH_MAX - 1),
        dst_path,
        dst_path_length & (PATH_MAX - 1));

	return 0;
}

/**
 * track_negative_dentry() - Tracks absent path components during path walks.
 *
 * When a negative dentry is encountered, store its cache key as a candidate for
 * the current path walk. The corresponding path exit decides whether the operation actually reports an
 * absent probe. This prevents intermediate negative dentries, such as O_CREAT candidates,
 * from being marked as reported before the final operation result is known.
 *
 * The reporting exits check the per-pip cache using the stored key.
 * We only insert once per walk — the first negative dentry is the one that matters. Subsequent
 * negative dentries in the same walk are ignored because an entry already exists.
 *
 * The dentry is still cache-hot at this point, so the BPF_CORE_READ of d_inode is essentially free.
 */
__attribute__((always_inline)) static inline int track_negative_dentry(struct dentry *dentry)
{
    if (!dentry || IS_ERR(dentry)) {
        return 0;
    }

    // Only interested in negative dentries (d_inode == NULL means path component doesn't exist).
    // This check is very cheap because the dentry was just returned by the path lookup.
    if (BPF_CORE_READ(dentry, d_inode) != NULL) {
        return 0;
    }

    // These hooks run system-wide; only track candidates whose exit hooks will consume them.
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    u64 pid_tgid = bpf_get_current_pid_tgid();

    // Preserve the first negative-dentry key for this walk.
    if (bpf_map_lookup_elem(&should_send_absent_probe, &pid_tgid) != NULL) {
        return 0;
    }

    neg_dentry_cache_key candidate = {
        .dentry_ptr = ptr_to_long(dentry),
        .d_parent_ptr = ptr_to_long(BPF_CORE_READ(dentry, d_parent)),
        .d_name_hash_len = BPF_CORE_READ(dentry, d_name.hash_len),
    };

    if (bpf_map_update_elem(&should_send_absent_probe, &pid_tgid, &candidate, BPF_NOEXIST)) {
        report_ring_buffer_error(runner_pid, "[ERROR]: Could not update should_send_absent_probe map");
    }

    return 0;
}

// Before Linux 7.0, step_into was the single funnel point for both fast and slow path
// component resolution. Linux 7.0 inlined its fast path, so lookup_fast observes
// negative dcache hits and step_into_slowpath observes negative slow lookups.
SEC("?fexit/step_into")
int BPF_PROG(step_into_exit, struct nameidata *nd, int flags, struct dentry *dentry, const char *ret)
{
    return track_negative_dentry(dentry);
}

SEC("?fexit/lookup_fast")
int BPF_PROG(lookup_fast_exit, struct nameidata *nd, struct dentry *ret)
{
    return track_negative_dentry(ret);
}

// The outer parent exit spans retries. Clear the previous attempt's candidate before
// a non-RCU walk starts; ordinary RCU attempts do not touch the maps.
// path_init has a kernel symbol but lacks BTF function information on supported builds.
SEC("?kprobe/path_init")
int BPF_KPROBE(path_init_entry, struct nameidata *nd, unsigned flags)
{
    if (flags & LOOKUP_RCU) {
        return 0;
    }

    // Skip PID validation (namespace-PID resolution and the pid_map lookup) for performance.
    // The key identifies only the current thread, so this cannot delete another thread's
    // candidate, and unmonitored threads have no candidate.
    u64 pid_tgid = bpf_get_current_pid_tgid();
    bpf_map_delete_elem(&should_send_absent_probe, &pid_tgid);

    return 0;
}

// Attach on entry because step_into_slowpath may drop the dentry reference before returning.
SEC("?fentry/step_into_slowpath")
int BPF_PROG(
    step_into_slowpath_entry,
    struct nameidata *nd,
    int flags,
    struct dentry *dentry)
{
    return track_negative_dentry(dentry);
}

/**
 * path_lookupat_exit() - Handles path resolutions.
 *
 * Used for tracing absent probes when called by system calls like `stat` or `chmod`. Present ones
 * are handled by security_inode_get_attr()
  */
SEC("fexit/path_lookupat")
int BPF_PROG(path_lookupat_exit, struct nameidata *nd, unsigned flags, struct path *path, int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Always consume and clean up any candidate a path-walk hook inserted during
    // this walk. This must happen before any early return because:
    // - On success (ret == 0): step_into shouldn't have seen a negative dentry, but during
    //   retries (after -ECHILD/-ESTALE) a stale entry from a previous aborted walk may linger.
    // - On -ECHILD/-ESTALE: the walk will be retried — don't carry stale state into the retry.
    u64 pid_tgid = bpf_get_current_pid_tgid();
    neg_dentry_cache_key candidate = {};
    neg_dentry_cache_key *candidate_ptr = bpf_map_lookup_elem(&should_send_absent_probe, &pid_tgid);
    bool has_candidate = candidate_ptr != NULL;
    if (has_candidate) {
        candidate = *candidate_ptr;
        bpf_map_delete_elem(&should_send_absent_probe, &pid_tgid);
    }

    // We really only care about absent probes, as present ones will be handled by the security layer
    // So if the lookup succeeds (exit code 0) we don't send any event
    if (ret == 0)
    {
        return 0;
    }

    // -ECHILD and -ESTALE trigger retries by filename_lookup (RCU → non-RCU → REVAL).
    // These are not real errors — the walk will be retried, so don't report anything.
    if (ret == -ECHILD || ret == -ESTALE)
    {
        return 0;
    }

    // A missing key can mean insertion failed or lookup failed before a negative dentry was
    // observed, including ENOENT for a deleted directory. Preserve failure reporting;
    // only a stored key found in the per-pip cache identifies a duplicate.
    if (has_candidate && !should_send_neg_dentry(runner_pid, &candidate))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    
    int path_length = nameidata_to_string(temp_path, nd) & (PATH_MAX - 1);

    // The path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    if (!should_send_string(runner_pid, kGenericProbe, temp_path, path_length))
    {
        return 0;
    }

    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(path_lookupat),
        // This represents an absent probe, and therefore resolution is not possible. Managed side will deal with it.
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ 0,
        /* error */ ret,
        temp_path,
        path_length
    );

    if (has_candidate) {
        mark_neg_dentry_reported(runner_pid, &candidate);
    }

    return 0;
}

__attribute__((always_inline)) static inline int parentat_exit_common(
    const struct nameidata *nd,
    int dfd,
    const struct filename *name,
    int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Always consume and clean up any candidate a path-walk hook inserted during
    // this walk. This must happen before any early return because:
    // - On success (ret == 0): step_into shouldn't have seen a negative dentry, but during
    //   retries (after -ECHILD/-ESTALE) a stale entry from a previous aborted walk may linger.
    // - On -ECHILD/-ESTALE: the walk will be retried — don't carry stale state into the retry.
    u64 pid_tgid = bpf_get_current_pid_tgid();
    neg_dentry_cache_key candidate = {};
    neg_dentry_cache_key *candidate_ptr = bpf_map_lookup_elem(&should_send_absent_probe, &pid_tgid);
    bool has_candidate = candidate_ptr != NULL;
    if (has_candidate) {
        candidate = *candidate_ptr;
        bpf_map_delete_elem(&should_send_absent_probe, &pid_tgid);
    }

    // We really only care about absent probes, as present ones will be handled by the security layer
    // So if the lookup succeeds (exit code 0) we don't send any event
    if (ret == 0)
    {
        return 0;
    }

    // -ECHILD and -ESTALE trigger retries by __filename_parentat (RCU → non-RCU → REVAL).
    // These are not real errors — the walk will be retried, so don't report anything.
    if (ret == -ECHILD || ret == -ESTALE)
    {
        return 0;
    }

    // A missing key can mean insertion failed or lookup failed before a negative dentry was
    // observed, including ENOENT for a deleted directory. Preserve failure reporting;
    // only a stored key found in the per-pip cache identifies a duplicate.
    if (has_candidate && !should_send_neg_dentry(runner_pid, &candidate))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    int path_length = (nd != NULL
        ? nameidata_to_string(temp_path, nd)
        : fd_filename_to_string(temp_path, dfd, name)) & (PATH_MAX - 1);

    // The path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    if (!should_send_string(runner_pid, kGenericProbe, temp_path, path_length))
    {
        return 0;
    }

    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(path_parentat),
        // This represents an absent probe, and therefore resolution is not possible. Managed side will deal with it.
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ 0,
        /* error */ ret,
        temp_path,
        path_length
    );

    if (has_candidate) {
        mark_neg_dentry_reported(runner_pid, &candidate);
    }

    return 0;
}

// Legacy inner exit; SetAutoLoad selects the outer hook on Linux 7+.
SEC("?fexit/path_parentat")
int BPF_PROG(path_parentat, struct nameidata *nd, unsigned flags, struct path *parent, int ret)
{
    return parentat_exit_common(nd, 0, NULL, ret);
}

// __filename_parentat retries path_parentat internally: -ECHILD without RCU, then
// -ESTALE with LOOKUP_REVAL. This fexit hook runs once per invocation, after those
// internal attempts, and sees only the final result. path_init_entry handles
// candidate cleanup between attempts.
SEC("?fexit/__filename_parentat")
int BPF_PROG(
    filename_parentat_exit,
    int dfd,
    struct filename *name,
    unsigned flags,
    struct path *parent,
    struct qstr *last,
    int *type,
    const struct path *root,
    int ret)
{
    // getname failures return before any parent walk and have no filename to report.
    if (IS_ERR(name)) {
        return 0;
    }

    return parentat_exit_common(NULL, dfd, name, ret);
}

/**
 * path_openat_exit() - Handles path resolutions.
 *
 * Used for `open` system calls essentially on the final component.
 */
SEC("fexit/path_openat")
int BPF_PROG(path_openat_exit, struct nameidata *nd, const struct open_flags *op, unsigned flags, struct file * ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Always clean up any candidate a path-walk hook inserted during this walk,
    // before any early return. On -ECHILD/-ESTALE the walk will be retried and we must not
    // carry stale state into the retry. path_openat reports and deduplicates its own result,
    // so an intermediate O_CREAT candidate is discarded rather than committed to the cache.
    u64 pid_tgid = bpf_get_current_pid_tgid();
    bpf_map_delete_elem(&should_send_absent_probe, &pid_tgid);

    // -ECHILD and -ESTALE trigger retries by do_filp_open (RCU → non-RCU → REVAL).
    // These are not real errors — the walk will be retried, so don't report anything.
    // Additionally, reading nd->inode after an -ECHILD return is unsafe: terminate_walk
    // has already called rcu_read_unlock(), so nd->inode could be a stale pointer.
    if (PTR_ERR(ret) == -ECHILD || PTR_ERR(ret) == -ESTALE)
    {
        return 0;
    }

    // Unclear if we can trust the mode when the file is not found, so pin the mode to 0 in that case so it represent a non-existent file
    mode_t mode = PTR_ERR(ret) != -ENOENT ? BPF_CORE_READ(nd, inode, i_mode) : 0;

    // Don't bother reporting writes to non-files. 
    if (is_non_file(mode))
    {
        return 0;
    }

    // When openat succeeded, the return value points to the corresponding file structure. Let's check the cache to see whether
    // we have sent this before.
    if (!IS_ERR(ret))
    {
        struct path path = BPF_CORE_READ(ret, f_path);
        if (!should_send_path(runner_pid, kGenericProbe, &path))
        {
            return 0;
        }
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }

    int path_length;
    // If openat failed, there is no file structure associated with the path. We need to get the path from nameidata instead
    if (IS_ERR(ret)) {
        path_length = nameidata_to_string(temp_path, nd) & (PATH_MAX - 1);

        // The path comes from user side and it may not be canonicalized
        path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
        if (path_length < 0 || path_length >= PATH_MAX) {
            report_path_canonicalization_error(runner_pid);
            return 0;
        }

        // Check the string cache.
        if (!should_send_string(runner_pid, kGenericProbe, temp_path, path_length))
        {
            return 0;
        }
    }
    // If the openat succeeded, the return value points to the corresponding file structure. Let's get the path from there.
    // Observe we already checked the event cache above in this case
    else {
        struct path path = BPF_CORE_READ(ret, f_path);
        path_length = path_to_string(temp_path, &path) & (PATH_MAX - 1);
    }

    // This avoids a verifier quirk where it complains about a registry spill. The result of PTR_ERR is a long
    // which can be casted to an int, but the verifier doesn't seem to like it.
    // Just preserve the no error case, -ENOENT and a generic error for all other cases. We don't really care about the exact error code here.
    int error = !IS_ERR(ret) 
        ? 0
        : PTR_ERR(ret) == -ENOENT
            ? -ENOENT
            : -EPERM; // Generic error for all other cases

    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(path_openat),
        // If the openat succeeded, the path comes from kernel internals, so we don't need to fully resolve it. Otherwise, openat failed and attempting to resolve it
        // will likely follow the same fate. So in both cases, we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ error,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * security_file_open_enter() - Security hook for any system calls that may open a file.
 */
SEC("fentry/security_file_open")
int BPF_PROG(security_file_open_enter, struct file *file)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    struct path path = BPF_CORE_READ(file, f_path);

    mode_t mode = get_mode_from_file(file);

    // Don't bother reporting writes to non-files
    if (is_non_file(mode))
    {
        return 0;
    }

    if (!should_send_path(runner_pid, kGenericProbe, &path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, &path) & (PATH_MAX - 1);

    // Always send this as a probe, even if the open call ends up creating the file
    // For the latter, we will catch this in the mknod call.
    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(security_file_open),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * security_file_permission_enter() - Security hook for any system calls that may access an already open file.
 *
 * Depending on the mask, this can be a read or a write operation.
 */
SEC("fentry/security_file_permission")
int BPF_PROG(security_file_permission_enter, struct file *file, int mask)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    struct path path = BPF_CORE_READ(file, f_path);

    mode_t mode = get_mode_from_file(file);

    // Don't bother reporting writes to non-files
    if (is_non_file(mode))
    {
        return 0;
    }

    // From all the possible values of mask, only MAY_READ and MAY_WRITE seem to be used by the kernel when calling
    // security_file_permission
    operation_type eventType = mask == MAY_READ ? kGenericRead : kGenericWrite;

    if (!should_send_path(runner_pid, eventType, &path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }

    unsigned int path_length = path_to_string(temp_path, &path) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        eventType,
        KERNEL_FUNCTION(security_file_permission),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * security_path_symlink_enter() - Security hook for creating symlinks.
 */
SEC("fentry/security_path_symlink")
int BPF_PROG(security_path_symlink_enter, const struct path *parent_dir, struct dentry *dentry,
			  const char *old_name)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Observe this operation does not imply a read/probe on the target of the symlink (old_name).
    // A traversal to the target is what we should care about
    const char *atom = (const char *)BPF_CORE_READ(dentry, d_name.name);
    if (!atom)
    {
        return 0;
    }

    struct path path = {.dentry = dentry, .mnt = BPF_CORE_READ(parent_dir, mnt)};
    
    if (!should_send_path(runner_pid, kGenericWrite, &path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    path_to_string(temp_path, parent_dir);
    unsigned int path_length = combine_paths(temp_path, atom) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(security_path_symlink),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ get_mode(dentry),
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * security_path_mknod_enter() - Checks permission for creating special files.
 *
 * Note that this hook is called even if mknod operation is being done for a regular file.
 */
SEC("fentry/security_path_mknod")
int BPF_PROG(security_path_mknod_enter, const struct path *parent_dir, struct dentry *dentry, umode_t mode, unsigned int dev)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Don't bother reporting writes to non-files
    if (is_non_file(mode))
    {
        return 0;
    }

    struct path path = {.dentry = dentry, .mnt = BPF_CORE_READ(parent_dir, mnt)};

    if (!should_send_path(runner_pid, kCreate, &path))
    {
        return 0;
    }
    
    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = deref_path_info(temp_path, dentry, BPF_CORE_READ(parent_dir, mnt)) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        kCreate,
        KERNEL_FUNCTION(security_path_mknod),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * security_inode_getattr_exit() - Checks permission for retrieving the attributes of an inode
 *
 * This function is traced to identify present probes
 */
SEC("fexit/security_inode_getattr")
int BPF_PROG(security_inode_getattr_exit, const struct path *path, int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // We only care about reporting the successful cases. Unsuccesful ones are
    // covered by path_lookupat
    if (ret != 0)
    {
        return 0;
    }

    // Don't bother reporting writes to non-files
    mode_t mode = get_mode_from_path(path);
    if (is_non_file(mode))
    {
        return 0;
    }

    operation_type operation = kGenericRead;

    // Turn this operation into a probe if the pip has the corresponding option enabled.
    struct sandbox_options *options = bpf_map_lookup_elem(&sandbox_options_per_pip, &runner_pid);
    if (options && options->security_inode_getattr_is_probe) {
        operation = kGenericProbe;
    }

    if (!should_send_path(runner_pid, operation, path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, path) & (PATH_MAX - 1);

    // See the comment in execve_common() for why we need this bogus declaration
    struct path dummy_path = {.dentry = path->dentry};

    submit_file_access(
        runner_pid,
        operation,
        KERNEL_FUNCTION(security_inode_getattr),
        // A path coming from a dentry is always fully resolved
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * readlink_enter() - Call for reading a symlink.
 * We cannot hook into a Linux Security Module (LSM) function to do this. See the comment in readlink_exit for more details. But we still
 * want to use the path cache for readlink, since it is a common source of file accesses. The readlink syscalls just give us 
 * raw strings and using the string cache is slow (and only used when the ringbuffer is under memory pressure). So this is
 * the way we do it:
 * 1) At readlink/readlinkat syscall entry, mark the current filename lookup as a readlink operation.
 * 2) In filename_lookup_exit (called by readlink to resolve the path), we check whether the pid_tgid is in the map. If it is, this means this filename lookup is being 
 *    done for a readlink operation, so we check the path cache for the struct path corresponding to this filename and update the map entry to signal whether the path is 
 *    in the cache or not.
 * 3) At syscall exit, check whether the path was in the cache and remove the entry from the map since we
 *    don't need it anymore.
 * Check https://github.com/torvalds/linux/blob/05f7e89ab9731565d8a62e3b5d1ec206485eeb0b/fs/stat.c#L563 for the readlink implementation and how it relies on filename_lookup 
 * to resolve the path.
 * This is a bit convoluted, but it allows us to leverage the path cache for readlinks. The same strategy could be applied to other syscalls that take raw strings and
 * are a common source of accesses, but for now we just apply it to readlink since it is the most common one.
 */
__attribute__((always_inline)) static inline int readlink_enter(void)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Add the pid_tgid to the map to signal filename_lookup that we want to know whether the struct path representing this path exists in the path cache.
    // This initial value is not arbitrary, as filename_lookup_exit may not update it on error.
    u64 pid_tgid = bpf_get_current_pid_tgid();
    u8 should_send_path = true;
    long ret = bpf_map_update_elem(&should_send_readlink, &pid_tgid, &should_send_path, BPF_ANY);

    if (ret != 0) {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not insert into readlink_hash map");
    }

    return 0;
}

/**
 * filename_lookup_exit() - This is called after the kernel looks up a filename and retrieves the corresponding struct path.
 * Check readlink_enter for the rationale behind this function and the overall strategy for handling readlink accesses.
 */
SEC("fexit/filename_lookup")
int BPF_PROG(filename_lookup_exit, int dfd, struct filename *name, unsigned flags,
		    struct path *path, const struct path *root, int ret)
{
    // If the lookup failed, there is no path to check against the cache, so just return.
    if (ret != 0)
    {
        return 0;
    }

    u64 pid_tgid = bpf_get_current_pid_tgid();
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Check if the current lookup is being done for a readlink call by checking the presence of the pid_tgid in the map. 
    // If it is not present, this means this is a lookup unrelated to readlink, and we don't need to do anything here.
    u8 *value = bpf_map_lookup_elem(&should_send_readlink, &pid_tgid);
    if (!value)
    {
        return 0;
    }

    // The struct filename should be valid here since the lookup is returning a 0 exit code. So here we should be able to check whether 
    // we have seen this path before in the path cache
    // This is for the readlink operation to consume, which emits a read.
    // We could consider generalizing this strategy to other syscalls as well, where we handle raw strings instead of struct paths.
    // In that case we'd have to model a way to request specific operations. For the time being we just hardcode this for readlink.
    // Observe we have a pointer to the map value, so we can update it directly here and that will modify the value in the map.
    *value = should_send_path(runner_pid, kGenericRead, path);

    return 0;
}

/**
 * readlink_exit() - Call for reading a symlink.
 * Unfortunately we cannot use security_inode_readlink because it only takes a dentry
 * and the mount is missing. Without the mount we cannot successfully resolve a path. In addition to that,
 * readlink can be called for files that are not symlinks. In that case a read is actually performed, but security_inode_readlink is 
 * not called at all, so we would miss those accesses if we relied on that function.
 * The pathname belongs to user space (__user on the kernel side).
 */
__attribute__((always_inline)) static inline int readlink_exit(long ret, int dfd, const char *pathname)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    u64 pid_tgid = bpf_get_current_pid_tgid();
    u8 *should_send_path = bpf_map_lookup_elem(&should_send_readlink, &pid_tgid);
    if (!should_send_path)
    {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not find pid_tgid in readlink_hash map");
        return 0;
    }

    // Copy the value to a local variable before deleting the map entry, as after we delete the entry we won't be able to access it anymore.
    bool should_send = *should_send_path;
    // We have done the cache check in filename_lookup_exit, so we know whether this path is in the cache or not. 
    // We can remove the entry from the map now since we don't need it anymore, and this also avoids leaving stale entries in the map that 
    // could cause issues for future lookups.
    bpf_map_delete_elem(&should_send_readlink, &pid_tgid);

    if (!should_send)
    {
        // This means that the corresponding filename_lookup_exit found the path in the cache, so we shouldn't send this event.
        return 0;
    }

    // If readlink failed with a file not found, we don't need to report anything since this access is going to get
    // caught by path_lookupat
    // Observe we are not tracing security_inode_readlink, so if the path exists (but it is not a symlink), we still
    // need to report it here.
    if (ret == -ENOENT)
    {
        return 0;
    }

    // At this point we know we need to report this readlink access, so let's construct the final path.
    // Need to copy the filename from user space
    // retrieve temporary filepath storage
    char* temp_pathname = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_pathname)
    {
        return 0;
    }
    int length = bpf_core_read_user_str(temp_pathname, PATH_MAX, pathname);
    if (length <= 0)
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ONE);
    if (!temp_path)
    {
        return 0;
    }
    int path_length = fd_string_to_string(temp_path, dfd, temp_pathname, /* user_strings */ false) & (PATH_MAX - 1);

    // The path comes from user space and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    submit_file_access(
        runner_pid,
        // Setting the operation type to kReadLink here will consider this a read on this directory rather than an enumerate on the client side.
        // The conceptual operation is still a read.
        kReadLink,
        KERNEL_FUNCTION(do_readlinkat),
        // The path comes from user side, it may contain symlinks that need to be resolved. However we need to not resolve the final component,
        // as readlink is supposed to read the symlink itself, not the target.
        resolveIntermediates,
        pid,
        /* child_pid */ 0,
        // If the call was successful, it means the symlink is legit.
        // We don't know whether the symlink points to a file or a directory, so we set the mode to 0 and let the user side resolve it.
        // The mode being retrieved and set on user side is not ideal since there is the small chance of a race, 
        // where the status of the path changed.
        /* mode */ 0,
        // If the call failed, we set the error code to the return value, otherwise we set it to 0 since in that
        // case ret just represents the number of bytes copied
        /* error */ ret < 0 ? ret : 0,
        temp_path,
        path_length
    );

    return 0;
}

// The readlink hooks attach to the syscall table entry points rather than do_readlinkat, since the compiler is free to
// clone or inline do_readlinkat (e.g. some kernels only expose do_readlinkat.part.0). Syscall table entries are only
// invoked indirectly, so they are always attachable. The wrappers receive the saved user registers. The argument
// registers differ between 64-bit and 32-bit callers.
SEC("fentry/__x64_sys_readlink")
int BPF_PROG(x64_sys_readlink_entry, const struct pt_regs *regs)
{
    (void)regs;
    return readlink_enter();
}

SEC("fexit/__x64_sys_readlink")
int BPF_PROG(x64_sys_readlink_exit, const struct pt_regs *regs, long ret)
{
    return readlink_exit(ret, AT_FDCWD, (const char *)BPF_CORE_READ(regs, di));
}

SEC("fentry/__x64_sys_readlinkat")
int BPF_PROG(x64_sys_readlinkat_entry, const struct pt_regs *regs)
{
    (void)regs;
    return readlink_enter();
}

SEC("fexit/__x64_sys_readlinkat")
int BPF_PROG(x64_sys_readlinkat_exit, const struct pt_regs *regs, long ret)
{
    return readlink_exit(ret, (int)BPF_CORE_READ(regs, di), (const char *)BPF_CORE_READ(regs, si));
}

// 32-bit callers. These entry points only exist when the kernel is built with CONFIG_IA32_EMULATION, which is the case
// for all supported distros. On a kernel built without it (e.g. some minimal or hardened kernels), these hooks fail to
// attach and the sandbox fails to load. Booting with ia32_emulation=false is fine: the functions are still present.
// 32-bit pointers have to be zero-extended.
SEC("fentry/__ia32_sys_readlink")
int BPF_PROG(ia32_sys_readlink_entry, const struct pt_regs *regs)
{
    (void)regs;
    return readlink_enter();
}

SEC("fexit/__ia32_sys_readlink")
int BPF_PROG(ia32_sys_readlink_exit, const struct pt_regs *regs, long ret)
{
    return readlink_exit(ret, AT_FDCWD, (const char *)(u64)(u32)BPF_CORE_READ(regs, bx));
}

SEC("fentry/__ia32_sys_readlinkat")
int BPF_PROG(ia32_sys_readlinkat_entry, const struct pt_regs *regs)
{
    (void)regs;
    return readlink_enter();
}

SEC("fexit/__ia32_sys_readlinkat")
int BPF_PROG(ia32_sys_readlinkat_exit, const struct pt_regs *regs, long ret)
{
    return readlink_exit(ret, (int)BPF_CORE_READ(regs, bx), (const char *)(u64)(u32)BPF_CORE_READ(regs, cx));
}

// security_inode_follow_link_exit() - symlink traversal
// security_inode_follow_link only takes the dentry of the link, but the mount is needed to build the path.
// On every supported kernel, the caller (pick_link, or get_link on older kernels) pushes the link onto the
// current task's nameidata stack before invoking this hook, so the complete struct path is read from there.
// Unlike pick_link or step_into, this LSM hook cannot be inlined, so the same hook works on all kernels.
SEC("fexit/security_inode_follow_link")
int BPF_PROG(security_inode_follow_link_exit, struct dentry *dentry, struct inode *inode, bool rcu, int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // If the follow link failed, we don't need to report anything here. Probes should be caught by lookupat
    if (ret != 0)
    {
        return 0;
    }

    struct task_struct *task = bpf_get_current_task_btf();
    struct nameidata *nd = BPF_CORE_READ(task, nameidata);
    if (!nd)
    {
        report_ring_buffer_error(runner_pid, "[ERROR] security_inode_follow_link called without a nameidata.");
        return 0;
    }

    unsigned int depth = BPF_CORE_READ(nd, depth);
    // stack[depth - 1] is the link being followed. Use the CO-RE size of struct saved since it is kernel-internal.
    struct saved *last = (struct saved *)((char *)BPF_CORE_READ(nd, stack) + (u64)(depth - 1) * bpf_core_type_size(struct saved));
    struct path link;
    if (BPF_CORE_READ_INTO(&link, last, link) != 0 || link.dentry != dentry)
    {
        report_ring_buffer_error(runner_pid, "[ERROR] Could not retrieve the link path from the nameidata stack.");
        return 0;
    }

    if (!should_send_path(runner_pid, kGenericRead, &link))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }

    unsigned int path_length = path_to_string(temp_path, &link) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        kGenericRead,
        KERNEL_FUNCTION(pick_link_enter),
        // The path comes from kernel internals, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ get_mode_from_path(&link),
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}
/**
 * security_path_chown() - Security hook for chown.
 */
SEC("fentry/security_path_chown")
int BPF_PROG(security_path_chown, const struct path *path)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Don't bother reporting writes to non-files
    mode_t mode = get_mode_from_path(path);
    if (is_non_file(mode))
    {
        return 0;
    }

    if (!should_send_path(runner_pid, kGenericWrite, path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, path) & (PATH_MAX - 1);

    // See the comment in execve_common() for why we need this bogus declaration
    struct path dummy_path = {.dentry = path->dentry};

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(security_path_chown),
        // The path comes from kernel internals, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );
	return 0;
}

/**
 * security_path_chmod() - Security hook for chmod.
 */
SEC("fentry/security_path_chmod")
int BPF_PROG(security_path_chmod, const struct path *path)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Don't bother reporting writes to non-files
    mode_t mode = get_mode_from_path(path);
    if (is_non_file(mode))
    {
        return 0;
    }
    
    if (!should_send_path(runner_pid, kGenericWrite, path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, path) & (PATH_MAX - 1);

    // See the comment in execve_common() for why we need this bogus declaration
    struct path dummy_path = {.dentry = path->dentry};

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(security_path_chmod),
        // The path comes from kernel internals, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

	return 0;
}

/**
 * security_file_truncate() - Security hook for truncate.
 */
SEC("fentry/security_file_truncate")
int BPF_PROG(security_file_truncate, struct file *file)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    struct path path = BPF_CORE_READ(file, f_path);

    // Don't bother reporting writes to non-files
    mode_t mode = get_mode_from_path(&path);
    if (is_non_file(mode))
    {
        return 0;
    }

    if (!should_send_path(runner_pid, kGenericWrite, &path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, &path) & (PATH_MAX - 1);

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(security_file_truncate),
        // The path comes from kernel internals, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * vfs_utimes() - Security hook for utimes family.
 */
SEC("fentry/vfs_utimes")
int BPF_PROG(vfs_utimes, const struct path *path)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Don't bother reporting writes to non-files
    mode_t mode = get_mode_from_path(path);
    if (is_non_file(mode))
    {
        return 0;
    }

    if (!should_send_path(runner_pid, kGenericWrite, path))
    {
        return 0;
    }

    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path)
    {
        return 0;
    }
    unsigned int path_length = path_to_string(temp_path, path) & (PATH_MAX - 1);

    // See the comment in execve_common() for why we need this bogus declaration
    struct path dummy_path = {.dentry = path->dentry};

    submit_file_access(
        runner_pid,
        kGenericWrite,
        KERNEL_FUNCTION(vfs_utimes),
        // The path comes from kernel internals, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ mode,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * do_faccessat_exit() - Handles faccessat system call.
 *
 * Used for checking access permissions on a file.
 * In principle we don't really care about permission checks, but some consumers use this syscall
 * to infer whether a file is present or not (e.g. JS fs.existsSync uses access under the hood).
 * This syscall does not call any of the Linux Security Module (LSM) functions we do trace. It calls security_inode_permission,
 * but we cannot hook into that because we cannot infer a path from an inode alone. It also calls into pathlookupat,
 * which we do trace, but only for unsuccessful lookups. Therefore we need to trace this function explicitly.
 */
SEC("fexit/do_faccessat")
int BPF_PROG(do_faccessat, int dfd, const char /*__user*/ *user_filename, int mode, int flags, int ret)
{
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // We only care about the successful case. The unsuccesful one results in a probe,
    // which will be tracked by lookupat
    if (ret != 0) {
        return 0;
    }

    // Copy the filename from user space
    char* filename = bpf_map_lookup_elem(&tmp_paths, &ONE);
    if (!filename) {
        return 0;
    }

    int length = bpf_core_read_user_str(filename, PATH_MAX, user_filename);
    if (length <= 0) {
        return 0;
    }

    // Now resolve the full path
    char* temp_path = bpf_map_lookup_elem(&tmp_paths, &ZERO);
    if (!temp_path) {
        return 0;
    }

    int path_length = fd_string_to_string(temp_path, dfd, filename, /* user string*/ false) & (PATH_MAX - 1);
   
    if (path_length <= 0) {
        return 0;
    }

    // The path comes from user side and it may not be canonicalized
    path_length = canonicalize_path(temp_path, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        report_path_canonicalization_error(runner_pid);
        return 0;
    }

    // Check the cache to see whether we have sent this before. 
    if (!should_send_string(runner_pid, kGenericProbe, temp_path, path_length)) {
        return 0;
    }

    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(do_faccessat),
        // filename path coming from user side, it may contain symlinks that need to be resolved
        fullyResolve,
        pid,
        /* child_pid */ 0,
        // We don't really know the mode here, so we set it to 0 and let the user side resolve it
        /* mode */ 0,
        /* error */ 0,
        temp_path,
        path_length
    );

    return 0;
}

/**
 * get_current_namespace_level() - Program to get the current task namespace level.
 * Called from userspace to retrieve the namespace level of the runner task.
 * This information is not available on user side, so we expose this bpf program for userspace to call into.
 * Having the level available allow us to directly index into the pid_namespace array without incurring into a more expensive lookup.
 */
SEC("syscall")
int get_current_namespace_level() {
    struct task_struct *task = (struct task_struct *)bpf_get_current_task();
    if (!task) {
        // This can actually never happen, just keeping the verifier happy
        return -1;
    }
    int level = BPF_CORE_READ(task, thread_pid, level);
    return level;
}

/**
 * Test program to write a test message to the ring buffer.
 * Not actually tracing anything, this gets called with bpf_prog_test_run_opts from user side for testing purposes. 
 */
SEC("syscall")
int test_write_ringbuf(struct test_write_ringbuf_args *args)
{
    pid_t pid = bpf_get_current_ns_pid();

    pid_t runner_pid = args->runner_pid;
    int args_number = args->number;

    void *file_access_ring_buffer = bpf_map_lookup_elem(&file_access_per_pip, &runner_pid);                     
    if (file_access_ring_buffer == NULL) {                                                                      
        report_file_access_buffer_not_found(runner_pid);                                                        
        return 0;                                                                                               
    }

    ebpf_event_debug *event = bpf_ringbuf_reserve(file_access_ring_buffer, sizeof(ebpf_event_debug), 0);
    if (!event) {
        return 0;
    }

    event->event_type = DEBUG;
    event->pid = pid;
    event->runner_pid = runner_pid;
    event->severity = EBPF_DEBUG_ERROR;
    BPF_SNPRINTF(event->message, PATH_MAX, "Test message number: %d", args_number);

    bpf_ringbuf_submit(event, 0);

    return 0;
}

/**
 * Test program to write two single-path probe event to the ring buffer.
 * The program makes sure the last path cache is cleaned up for the given cpu, so incrementality can be
 * tested reliably. It also makes sure that the cpu id is always the same for both probes.
 * Not actually tracing anything, this gets called with bpf_prog_test_run_opts from user side for testing purposes. 
 */
SEC("syscall")
int test_incremental_event(struct test_incremental_event_args *event) {
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }

    // Clean up the last path cache for this cpu, so we can have a deterministic test
    void *last_path_per_cpu = bpf_map_lookup_elem(&last_path_per_pip, &runner_pid);
    if (last_path_per_cpu == NULL) {
        report_last_path_per_cpu_not_found(runner_pid);
        return 0;
    }

    // There might not be an entry for this cpu, which is fine, it just means there is nothing to clean up
    __u32 current_cpu = bpf_get_smp_processor_id();
    bpf_map_delete_elem(last_path_per_cpu, &current_cpu);

    // retrieve temporary filepath storage
    int index = 0;
    char *temp = bpf_map_lookup_elem(&derefpaths, &index);
    if (!temp) {
        return 0;
    }

    int path_length = bpf_probe_read_str(temp, PATH_MAX, event->path1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        return 0;
    }

    // submit the first path
    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(test_synthetic),
        // This is a synthetic event, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ 0,
        /* error */ 0,
        temp,
        path_length & (PATH_MAX - 1)
    );

    // submit the second path
    path_length = bpf_probe_read_str(temp, PATH_MAX, event->path2);
    if (path_length < 0 || path_length >= PATH_MAX) {
        return 0;
    }

    // submit the second path
    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(test_synthetic),
        // This is a synthetic event, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ 0,
        /* error */ 0,
        temp,
        path_length & (PATH_MAX - 1)
    );

    return 0;
}

/**
 * Test program to write a single-path probe event to the ring buffer.
 * The program makes sure the last path cache is cleaned up for the given cpu, so incrementality can be
 * tested reliably. It also canonicalizes the path before sending it, so path canonicalization can be tested.
 * Not actually tracing anything, this gets called with bpf_prog_test_run_opts from user side for testing purposes. 
 */
SEC("syscall")
int test_path_canonicalization(struct test_path_canonicalization_args *event) {
    pid_t pid = bpf_get_current_ns_pid();
    pid_t runner_pid;
    if (!is_valid_pid(pid, &runner_pid)) {
        return 0;
    }   
 
    // Clean up the last path cache for this cpu, so we can have a deterministic test
    void *last_path_per_cpu = bpf_map_lookup_elem(&last_path_per_pip, &runner_pid);
    if (last_path_per_cpu == NULL) {
        report_last_path_per_cpu_not_found(runner_pid);
        return 0;
    }

    // There might not be an entry for this cpu, which is fine, it just means there is nothing to clean up
    __u32 current_cpu = bpf_get_smp_processor_id();
    bpf_map_delete_elem(last_path_per_cpu, &current_cpu);

    // retrieve temporary filepath storage
    char *temp = bpf_map_lookup_elem(&derefpaths, &ZERO);
    if (!temp) {
        return 0;
    }

    int path_length = bpf_probe_read_str(temp, PATH_MAX, event->path);
    if (path_length < 0 || path_length >= PATH_MAX) {
        return 0;
    }

    path_length = canonicalize_path(temp, path_length) & (PATH_MAX - 1);
    if (path_length < 0 || path_length >= PATH_MAX) {
        return 0;
    }

    // submit the path as a probe
    submit_file_access(
        runner_pid,
        kGenericProbe,
        KERNEL_FUNCTION(test_synthetic),
        // This is a synthetic event, so we don't need to resolve it
        noResolve,
        pid,
        /* child_pid */ 0,
        /* mode */ 0,
        /* error */ 0,
        temp,
        path_length & (PATH_MAX - 1)
    );

    return 0;
}