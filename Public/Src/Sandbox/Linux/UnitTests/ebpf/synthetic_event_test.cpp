// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#include <stdio.h>
#include <unistd.h>
#include <errno.h>
#include <cstdint>
#include <linux/types.h>
#include "ebpfcommon.h"
#include "test_utils.hpp"

static int RunTestProgram(const char* program_name, void* context, uint32_t context_size) {
    int write_event = GetTestProgramFd(program_name);
    if (write_event < 0) {
        fprintf(stderr, "Failed to get fd for %s program: %s\n", program_name, strerror(errno));
        return 1;
    }

    LIBBPF_OPTS(bpf_test_run_opts, test_run_opts,
        .ctx_in = context,
        .ctx_size_in = context_size,
    );
    int result = bpf_prog_test_run_opts(write_event, &test_run_opts);
    int saved_errno = errno;
    close(write_event);
    if (result != 0) {
        fprintf(stderr, "Failed to run %s program: %s\n", program_name, strerror(saved_errno));
        return 1;
    }
    if (test_run_opts.retval != 0) {
        fprintf(stderr, "%s program returned %u\n", program_name, test_run_opts.retval);
        return 1;
    }

    fprintf(stdout, "Success\n");
    return 0;
}

int main(int argc, char **argv) {
    bool incremental = argc == 4 && strcmp(argv[1], "incremental") == 0;
    bool canonicalize = argc == 3 && strcmp(argv[1], "canonicalize") == 0;
    if (!incremental && !canonicalize) {
        fprintf(stderr, "Usage: %s incremental path1 path2\n"
                        "       %s canonicalize path\n", argv[0], argv[0]);
        return 1;
    }
    for (int i = 2; i < argc; i++) {
        if (strlen(argv[i]) >= PATH_MAX) {
            fprintf(stderr, "Path argument %d exceeds the maximum length\n", i - 1);
            return 1;
        }
    }

    fprintf(stdout, "Sending synthetic EBPF %s event\n", argv[1]);
    if (canonicalize) {
        test_path_canonicalization_args args = {};
        strcpy(args.path, argv[2]);
        return RunTestProgram("test_path_canonicalization", &args, sizeof(args));
    }

    test_incremental_event_args args = {};
    strcpy(args.path1, argv[2]);
    strcpy(args.path2, argv[3]);
    return RunTestProgram("test_incremental_event", &args, sizeof(args));
}
