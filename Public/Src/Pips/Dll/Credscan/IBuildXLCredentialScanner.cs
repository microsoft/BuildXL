// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading.Tasks;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Collections;
using BuildXL.Utilities.Core;

namespace BuildXL.Pips.Builders
{
    /// <summary>
    /// Outcome of scanning a block of environment variables for credentials.
    /// </summary>
    public enum CredentialScanOutcome
    {
        /// <summary>A credential was detected, or the scan failed or was canceled.</summary>
        Failed,

        /// <summary>All variables that required scanning were scanned and no credentials were detected.</summary>
        Succeeded,

        /// <summary>The scanner timed out before it could finish scanning the block.</summary>
        Timeout,
    }

    /// <summary>
    /// This is used to scan the environment variables for secrets using the credscan library.
    /// </summary>
    public interface IBuildXLCredentialScanner
    {
        /// <summary>
        /// This method adds the environment variables to be scanned for secrets.
        /// </summary>
        /// <returns>
        /// A task representing the scan outcome for this block of variables.
        /// </returns>
        Task<CredentialScanOutcome> PostEnvVarsForProcessingAsync(Process process, ReadOnlyArray<EnvironmentVariable> environmentVariables);

        /// <summary>
        /// This method ensures that credscan has completed scanning of the environment variables.
        /// Also performs appropriate error handling operations if any secrets are detected.
        /// </summary>
        IBuildXLCredentialScanResult Complete(PipExecutionContext context);
    }

    /// <summary>
    /// The result of a credential scan by a <see cref="IBuildXLCredentialScanner"/>
    /// </summary>
    public interface IBuildXLCredentialScanResult
    {
        /// <summary>
        /// True if a credential was detected in the scan
        /// </summary>
        bool CredentialDetected { get; }

        /// <summary>
        /// The collection of variables for which a credential was detected
        /// </summary>
        IReadOnlySet<string> EnvVarsWithDetections { get; }
    }
}
