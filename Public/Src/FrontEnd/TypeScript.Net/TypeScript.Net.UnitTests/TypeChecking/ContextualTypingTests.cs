// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using TypeScript.Net.Extensions;
using TypeScript.Net.Types;
using Xunit;

namespace Test.DScript.TypeChecking
{
    public sealed class ContextualTypingTests
    {
        [Fact]
        public void ParallelInferenceKeepsSharedFilterReceiverTyped()
        {
            string boundTypeLoss = null;
            CheckSharedInitializer(1, 0, ref boundTypeLoss);
            for (int attempt = 0; attempt < 2048; attempt++)
            {
                CheckSharedInitializer(16, attempt, ref boundTypeLoss);
            }

            Assert.True(boundTypeLoss == null, boundTypeLoss);
        }

        private static void CheckSharedInitializer(int concurrency, int attempt, ref string boundTypeLoss)
        {
            var host = new TestChecker(defaultModuleHasImplicitSemantics: true).SetDefaultPrelude();
            for (int file = 0; file < 16; file++)
            {
                host.AddSourceFileToDefaultModule(
                    "export const value" + file + " = Core.dll.sources;",
                    "consumer" + file + ".dsc");
            }

            host.AddSourceFileToDefaultModule(@"
interface InputFile { isWithin(directory: string): boolean; }
interface Arguments { sources: InputFile[]; }
declare function globInputs(): InputFile[];
declare function build(args: Arguments): Arguments;
export namespace Core {
    export const dll = build({ sources: globInputs().filter(f => !f.isWithin('SBOM')) });
}
", "producer.dsc");

            Assert.Empty(host.RunChecker(degreeOfParallelism: concurrency));
            var core = host.GetSourceFile("producer.dsc").Statements[4].Cast<IModuleDeclaration>();
            var declaration = core.Body.Cast<IModuleBlock>().Statements[0].Cast<IVariableStatement>().DeclarationList.Declarations[0];
            var build = declaration.Initializer.Cast<ICallExpression>();
            var args = build.Arguments[0].Cast<IObjectLiteralExpression>();
            var filter = args.Properties[0].Cast<IPropertyAssignment>().Initializer.Cast<ICallExpression>();
            var callback = filter.Arguments[0].Cast<IArrowFunction>();
            var predicate = callback.Body.Cast<IPrefixUnaryExpression>().Operand.Cast<ICallExpression>();
            var selector = predicate.Expression.Cast<IPropertyAccessExpression>();
            var checker = host.TypeChecker;
            var symbol = checker.GetSymbolAtLocation(selector);
            var type = checker.GetTypeAtLocation(selector.Expression);
            bool lostType = (type.Flags & TypeFlags.Any) != TypeFlags.None;
            if (lostType || symbol == null)
            {
                var signature = checker.GetResolvedSignature(filter);
                var first = signature.Parameters.Count == 0 ? null : signature.Parameters[0];
                var callbackInput = first == null ? null : checker.GetTypeOfSymbolAtLocation(first, filter);
                string observation =
                    $"After clean diagnostics: concurrency={concurrency}; attempt={attempt}; f={checker.TypeToString(type)}; " +
                    $"isWithin={symbol?.Name ?? "<missing>"}; filter parameters={signature.Parameters.Count}; " +
                    $"callback context={(callbackInput == null ? "<missing>" : checker.TypeToString(callbackInput))}.";
                if (concurrency > 1 && lostType && symbol != null)
                {
                    boundTypeLoss ??= observation;
                    return;
                }

                Assert.True(false, observation);
            }

            Assert.Equal("InputFile", type.Symbol.Name);
        }
    }
}
