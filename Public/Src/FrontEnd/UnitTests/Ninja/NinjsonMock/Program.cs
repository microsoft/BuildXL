// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace Test.BuildXL.FrontEnd.Ninja.NinjsonMock
{
    /// <summary>Ninja frontend test tool emitting a one-node graph that records its loaded Detours payload.</summary>
    internal static class Program
    {
        /// <summary>Returns 1 for missing shell/output settings or if neither/both DetoursServices.dll and DetoursServices2.dll are loaded; otherwise writes graph JSON.</summary>
        public static int Main(string[] args)
        {
            string shell = Environment.GetEnvironmentVariable("NINJA_GRAPH_MOCK_SHELL");
            string output = Environment.GetEnvironmentVariable("NINJA_GRAPH_MOCK_OUTPUT");
            if (string.IsNullOrEmpty(shell) || string.IsNullOrEmpty(output))
            {
                Console.Error.WriteLine("Mock shell and output must be configured.");
                return 1;
            }

            using var currentProcess = Process.GetCurrentProcess();
            var modules = currentProcess.Modules.Cast<ProcessModule>().Select(module => module.ModuleName).ToArray();
            bool hasForkPayload = modules.Any(name => string.Equals(name, "DetoursServices.dll", StringComparison.OrdinalIgnoreCase));
            bool hasPublicPayload = modules.Any(name => string.Equals(name, "DetoursServices2.dll", StringComparison.OrdinalIgnoreCase));
            if (hasForkPayload == hasPublicPayload)
            {
                Console.Error.WriteLine("Expected exactly one loaded Detours payload in the Ninja graph mock.");
                return 1;
            }

            string payload = hasPublicPayload ? "DetoursServices2.dll" : "DetoursServices.dll";
            var graph = new
            {
                Graph = new
                {
                    Targets = Array.Empty<object>(),
                    Nodes = new[]
                    {
                        new
                        {
                            rule = "observe",
                            command = $"{shell} \"echo payload={payload} > {output}\"",
                            inputs = Array.Empty<string>(),
                            outputs = new[] { output },
                            dependencies = Array.Empty<object>(),
                        },
                    },
                },
                FailureReason = string.Empty,
            };
            Console.WriteLine(JsonSerializer.Serialize(graph));
            return 0;
        }
    }
}
