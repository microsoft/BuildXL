// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Linq;

namespace GraphEmitter
{
    /// <summary>DirectGraph test emitter that reports the loaded sandbox payload before invoking the normal graph emitter.</summary>
    internal static class DetoursObservingEmitter
    {
        /// <summary>Returns 1 unless exactly one Detours payload is loaded; otherwise forwards arguments and the emitter's exit code.</summary>
        public static int Main(string[] args)
        {
            using var currentProcess = Process.GetCurrentProcess();
            var modules = currentProcess.Modules.Cast<ProcessModule>().Select(module => module.ModuleName).ToArray();
            bool hasForkPayload = modules.Any(name => string.Equals(name, "DetoursServices.dll", StringComparison.OrdinalIgnoreCase));
            bool hasPublicPayload = modules.Any(name => string.Equals(name, "DetoursServices2.dll", StringComparison.OrdinalIgnoreCase));
            if (hasForkPayload == hasPublicPayload)
            {
                Console.Error.WriteLine("Expected exactly one loaded Detours payload in the graph emitter.");
                return 1;
            }

            Console.Error.WriteLine($"payload={(hasPublicPayload ? "DetoursServices2.dll" : "DetoursServices.dll")}");
            return Program.Main(args);
        }
    }
}
