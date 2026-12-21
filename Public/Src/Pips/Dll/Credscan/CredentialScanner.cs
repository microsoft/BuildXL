// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Instrumentation.Common;
using BuildXL.Utilities.ParallelAlgorithms;
using Logger = BuildXL.Pips.Tracing.Logger;
using BuildXL.Tracing;
using BuildXL.Utilities.Collections;
#if (MICROSOFT_INTERNAL && NETCOREAPP)
using Microsoft.Security.Utilities;
#endif

namespace BuildXL.Pips.Builders
{
#if (MICROSOFT_INTERNAL && NETCOREAPP)
    /// <summary>
    /// This class is used to detect credentials in environment variables.
    /// </summary>
    /// <remarks>
    /// For now the implementation of the methods in the class are not yet finalized until sufficient information is collected from logging of the warnings on detection of credentials.
    /// </remarks>
    public sealed class CredentialScanner : IBuildXLCredentialScanner
    {
        private static readonly Task<CredentialScanOutcome> s_succeeded = Task.FromResult(CredentialScanOutcome.Succeeded);
        private static readonly Task<CredentialScanOutcome> s_failed = Task.FromResult(CredentialScanOutcome.Failed);
        private static readonly Task<CredentialScanOutcome> s_timeout = Task.FromResult(CredentialScanOutcome.Timeout);

        /// <summary>
        /// The dictionary is used as a cache to store the envvar(key, value), this is used to avoid scanning of the same env var multiple times.
        /// Each entry holds the shared scan outcome for that variable.
        /// </summary>
        private ConcurrentBigMap<EnvironmentVariable, TaskCompletionSource<CredentialScanOutcome>> m_scannedEnvVars = new();

        /// <summary>
        /// Concurrent bag to store a list of environment variables whose values are credentials and the associated pip info which is later used for logging.
        /// </summary>
        private readonly ConcurrentBag<(string envVarKey, Process process)> m_envVarsWithCredentials = new ConcurrentBag<(string, Process)>();
        private readonly CounterCollection<CredScanCounter> m_counters = new CounterCollection<CredScanCounter>();
        private readonly LoggingContext m_loggingContext;
        private readonly PipFragmentRenderer m_renderer;
        private readonly ActionBlockSlim<(string variable, string value, Process process, TaskCompletionSource<CredentialScanOutcome> completion)> m_credScanActionBlock;

        /// <summary>
        /// This list of user defined environment variables which are to ignored by the CredScan library.
        /// </summary>
        private readonly IReadOnlyList<string> m_credScanEnvironmentVariablesAllowList;

        private readonly SecretMasker m_secretMasker;
        private readonly CancellationToken m_cancellationToken;

        /// <nodoc/>
        public CredentialScanner(
            PathTable pathTable,
            LoggingContext loggingContext,
            IReadOnlyList<string> credScanEnvironmentVariablesAllowList = null,
            CancellationToken cancellationToken = default)
        {
            m_loggingContext = loggingContext;
            m_credScanEnvironmentVariablesAllowList = credScanEnvironmentVariablesAllowList;
            m_cancellationToken = cancellationToken;
            m_credScanActionBlock = ActionBlockSlim.Create<(string, string, Process, TaskCompletionSource<CredentialScanOutcome>)>(
                      degreeOfParallelism: Environment.ProcessorCount,
                      processItemAction: ScanForCredentials,
                      failFastOnUnhandledException: true,
                      cancellationToken: cancellationToken);
            m_renderer = new PipFragmentRenderer(pathTable);
            m_secretMasker = new SecretMasker(WellKnownRegexPatterns.PreciselyClassifiedSecurityKeys,
                              generateCorrelatingIds: true);

            // The 1ES Secret scanning team tells us these are good patterns to add on top of the PreciselyClassifiedSecurityKeys
            m_secretMasker.AddRegex(new LooseSasSecret());
            m_secretMasker.AddRegex(new UrlCredentials());
            m_secretMasker.AddRegex(new UnclassifiedJwt());
            m_secretMasker.AddRegex(new Pkcs12CertificatePrivateKeyBundle());
        }

        /// <summary>
        /// Method to send required envVars for CredentialScanning and logging of envVars with credentials.
        /// </summary>
        /// <remarks>Once <see cref="Complete"/> starts, new submissions are rejected, even if they are empty.</remarks>
        public Task<CredentialScanOutcome> PostEnvVarsForProcessingAsync(Process process, ReadOnlyArray<EnvironmentVariable> environmentVariables)
        {
            using (m_counters.StartStopwatch(CredScanCounter.PostDuration))
            {
                var scans = m_scannedEnvVars;
                // If this is null, the scanner was completed already. Just reject new submissions.
                if (scans == null)
                {
                    return s_failed;
                }

                List<Task<CredentialScanOutcome>> pending = null;
                bool rejected = false;
                bool timedOut = false;
                foreach (var env in environmentVariables)
                {
                    if (!env.Value.IsValid)
                    {
                        m_counters.IncrementCounter(CredScanCounter.NumSkipped);
                        continue;
                    }

                    if (!scans.TryGetValue(env, out var completion))
                    {
                        string name = m_renderer.Render(env.Name);
                        if (m_credScanEnvironmentVariablesAllowList?.Contains(name) == true)
                        {
                            continue;
                        }

                        string value = env.Value.ToString(m_renderer);
                        var candidate = new TaskCompletionSource<CredentialScanOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var entry = scans.GetOrAdd(env, candidate);
                        completion = entry.Item.Value;
                        if (!entry.IsFound)
                        {
                            m_counters.IncrementCounter(CredScanCounter.NumProcessed);
                            if (!m_credScanActionBlock.TryPost((name, value, process, completion)))
                            {
                                completion.TrySetResult(CredentialScanOutcome.Failed);
                            }
                        }
                        else
                        {
                            m_counters.IncrementCounter(CredScanCounter.NumSkipped);
                        }
                    }
                    else
                    {
                        m_counters.IncrementCounter(CredScanCounter.NumSkipped);
                    }

                    if (completion.Task.IsCompleted)
                    {
                        var outcome = completion.Task.Result;
                        rejected |= outcome == CredentialScanOutcome.Failed;
                        timedOut |= outcome == CredentialScanOutcome.Timeout;
                    }
                    else
                    {
                        (pending ??= new List<Task<CredentialScanOutcome>>()).Add(completion.Task);
                    }
                }

                // Submit every variable for detection reporting, even when the block's verdict is already known.
                if (rejected)
                {
                    return s_failed;
                }

                return pending == null ? (timedOut ? s_timeout : s_succeeded) : CompleteBlockAsync(pending, timedOut);
            }
        }

        private async Task<CredentialScanOutcome> CompleteBlockAsync(List<Task<CredentialScanOutcome>> pending, bool timedOut)
        {
            var all = Task.WhenAll(pending);
            var stopped = m_credScanActionBlock.Completion;
            if (await Task.WhenAny(all, stopped) != all && stopped.Status != TaskStatus.RanToCompletion)
            {
                // Canceled or failed: the remaining variables of the block will not be scanned.
                return CredentialScanOutcome.Failed;
            }

            // Either every pending scan finished, or the block completed normally, which means every queued variable was scanned.
            foreach (var outcome in await all)
            {
                if (outcome == CredentialScanOutcome.Failed)
                {
                    return CredentialScanOutcome.Failed;
                }

                timedOut |= outcome == CredentialScanOutcome.Timeout;
            }

            return timedOut ? CredentialScanOutcome.Timeout : CredentialScanOutcome.Succeeded;
        }

        /// <summary>
        /// This method is used to scan env variables for credentials.
        /// </summary>
        private void ScanForCredentials((string variable, string value, Process process, TaskCompletionSource<CredentialScanOutcome> completion) item)
        {
            using (m_counters.StartStopwatch(CredScanCounter.ScanDuration))
            {
                m_counters.IncrementCounter(CredScanCounter.NumScanCalls);

                // Converting the env variable into the below pattern.
                // Ex: string input = "password = Cr3d5c@n_D3m0_P@55w0rd";
                // The above example is one of the suggested patterns to represent the input string which is to be passed to the CredScan method.
                bool detected = m_secretMasker.DetectSecrets($"{item.variable} = {item.value}").Any();
                if (detected)
                {
                    m_envVarsWithCredentials.Add((item.variable, item.process));
                }

                item.completion.TrySetResult(detected ? CredentialScanOutcome.Failed : CredentialScanOutcome.Succeeded);
            }
        }

        /// <summary>
        /// Wait for the completion of the action block and log the detected credentials.
        /// </summary>
        /// <returns>The accumulated detections.</returns>
        public IBuildXLCredentialScanResult Complete(PipExecutionContext context)
        {
            // Close submissions before waiting for the queue to drain.
            var scans = Interlocked.Exchange(ref m_scannedEnvVars, null);
            using (m_counters.StartStopwatch(CredScanCounter.CompleteDuration))
            {
                m_credScanActionBlock.Complete();
                var completion = m_credScanActionBlock.Completion;
                bool timedOut = false;
                int credScanCompletionWaitTimeInMs = 60000;
                try
                {
                    if (!completion.Wait(credScanCompletionWaitTimeInMs))
                    {
                        timedOut = true;
                        Logger.Log.CredScanFailedToCompleteInfo(m_loggingContext, credScanCompletionWaitTimeInMs);
                    }
                }
                catch (AggregateException exception) when (
                    m_cancellationToken.IsCancellationRequested &&
                    exception.InnerExceptions.All(innerException => innerException is OperationCanceledException))
                {
                    // Cancellation is an expected completion state during build teardown.
                }
                finally
                {
                    bool scanStopped = completion.IsFaulted || completion.IsCanceled || m_cancellationToken.IsCancellationRequested;
                    if (scans != null && (scanStopped || timedOut))
                    {
                        var outcome = scanStopped ? CredentialScanOutcome.Failed : CredentialScanOutcome.Timeout;
                        foreach (var scan in scans.Values)
                        {
                            scan.TrySetResult(outcome);
                        }
                    }
                }
            }

            m_counters.LogAsStatistics("CredScan", m_loggingContext);

            if (m_envVarsWithCredentials.Count > 0)
            {
                foreach (var (envVarKey, process) in m_envVarsWithCredentials)
                {
                   Logger.Log.CredScanDetection(m_loggingContext, process.GetDescription(context), envVarKey);
                }
            }

            return new CredentialScannerResult(this);
        }

        /// <nodoc />
        public class CredentialScannerResult : IBuildXLCredentialScanResult
        {
            private readonly ReadOnlyHashSet<string> m_detectedVariables;
            internal CredentialScannerResult(CredentialScanner result) => m_detectedVariables = new ReadOnlyHashSet<string>(result.m_envVarsWithCredentials.Select(v => v.envVarKey));

            /// <inheritdoc />
            public bool CredentialDetected => m_detectedVariables.Count > 0;

            /// <inheritdoc />
            public IReadOnlySet<string> EnvVarsWithDetections => m_detectedVariables;
        }
    }
#endif
}
