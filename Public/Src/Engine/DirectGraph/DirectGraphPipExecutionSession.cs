// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BuildXL.Pips;
using BuildXL.Pips.Builders;
using BuildXL.Pips.Graph;
using BuildXL.Pips.Operations;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Instrumentation.Common;

namespace BuildXL.Engine.DirectGraph
{
    /// <summary>
    /// A process-scoped DirectGraph stream. Completing this stream never completes global graph admission.
    /// </summary>
    public sealed class DirectGraphPipExecutionSession : IDisposable
    {
        private readonly DirectGraphServer m_server;
        private readonly DirectGraphPipGraphBuilder m_builder;

        /// <summary>
        /// The process environment override. It is not part of the pip's declared environment or fingerprint.
        /// </summary>
        public KeyValuePair<string, string> ChannelEnvironmentVariable => new KeyValuePair<string, string>(Process.DirectGraphChannelEnvironmentVariable, m_server.Endpoint);

        /// <summary>The untracked, per-execution capability supplied to the creator.</summary>
        public KeyValuePair<string, string> AuthenticationTokenEnvironmentVariable => new KeyValuePair<string, string>(Process.DirectGraphAuthenticationTokenEnvironmentVariable, m_server.AuthenticationToken);

        /// <nodoc />
        public DirectGraphPipExecutionSession(
            PipExecutionContext context,
            IMutablePipGraph graph,
            IConfiguration configuration,
            Process creator,
            Func<ProcessBuilder> processBuilderFactory,
            LoggingContext loggingContext)
        {
            var helpers = new Dictionary<FullSymbol, PipConstructionHelper>();
            var provenance = creator.Provenance;
            string owningModule = provenance.ModuleName.ToString(context.StringTable);

            bool resolveHelper(string module, string symbol, out PipConstructionHelper helper, out string error)
            {
                helper = null;
                if (!string.Equals(module, owningModule, StringComparison.Ordinal))
                {
                    error = $"Execution-time pips must belong to their creator's module '{owningModule}', not '{module}'.";
                    return false;
                }

                if (FullSymbol.TryCreate(context.SymbolTable, (StringSegment)symbol, out var fullSymbol, out _) != FullSymbol.ParseResult.Success)
                {
                    error = $"Symbol '{symbol}' is not a valid execution-time pip symbol.";
                    return false;
                }

                if (!helpers.TryGetValue(fullSymbol, out helper))
                {
                    helper = PipConstructionHelper.Create(
                        context,
                        configuration.Layout.ObjectDirectory,
                        configuration.Layout.RedirectedDirectory,
                        configuration.Layout.TempDirectory,
                        graph,
                        provenance.ModuleId,
                        owningModule,
                        RelativePath.Invalid,
                        fullSymbol,
                        provenance.Token,
                        provenance.QualifierId,
                        pipCreatorSemiStableHash: creator.SemiStableHash);
                    helpers.Add(fullSymbol, helper);
                }

                error = null;
                return true;
            }

            m_builder = new DirectGraphPipGraphBuilder(
                context.PathTable,
                graph,
                configuration.Sandbox,
                processBuilderFactory,
                resolveHelper,
                (string module, FileOrDirectoryArtifact artifact, out string error) =>
                {
                    error = "Execution-time pips cannot export artifacts into frontend evaluation maps.";
                    return false;
                },
                loggingContext,
                traceOperation: false);
            m_server = new DirectGraphServer(m_builder);
            try
            {
                m_server.Start();
            }
            catch
            {
                m_server.Dispose();
                throw;
            }
        }

        /// <summary>Stops all stream handling before the creator can release its graph lifetime reservation.</summary>
        public Task ShutdownAsync() => m_server.ShutdownAsync();

        /// <summary>Checks protocol success after shutdown, without trusting the process exit code.</summary>
        public bool TryGetFailure(out string error)
        {
            if (m_builder.TryGetFirstRejection(out ulong operationId, out string rejection))
            {
                error = $"DirectGraph operation {operationId} was rejected: {rejection}";
                return true;
            }

            if (m_server.TryGetFailure(out string streamError))
            {
                error = $"DirectGraph stream failed: {streamError}";
                return true;
            }

            if (m_server.HasAcceptedStream && !m_builder.IsComplete)
            {
                error = "The process ended its DirectGraph stream without calling Complete.";
                return true;
            }

            error = null;
            return false;
        }

        /// <inheritdoc />
        public void Dispose() => m_server.Dispose();
    }
}
