// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using BuildXL.Engine.Cache;
using BuildXL.Engine.Cache.Artifacts;
using BuildXL.Engine.Cache.Fingerprints.TwoPhase;
using BuildXL.Engine;
using BuildXL.Utilities.Core;
using BuildXL.FrontEnd.Script.Constants;
using BuildXL.Utilities.Configuration.Mutable;
using Test.BuildXL.TestUtilities;
using Test.BuildXL.TestUtilities.Xunit;

namespace Test.BuildXL.EngineTestUtilities
{
    /// <summary>
    /// Helper to create Test Configuration
    /// </summary>
    public static class ConfigHelpers
    {
        /// <summary>
        /// Configures the engine to use an in-memory cache for testing
        /// </summary>
        public static BuildXLEngine ConfigureInMemoryCache(this BuildXLEngine engine, TestCache testCache = null)
        {
            if (engine.TestHooks == null)
            {
                engine.TestHooks = new EngineTestHooksData();
            }

            if (testCache != null)
            {
                engine.TestHooks.CacheFactory = () =>
                    {
                        return new EngineCache(
                            testCache.GetArtifacts(),
                            testCache.Fingerprints);
                    };
            }
            else
            {
                engine.TestHooks.CacheFactory = () =>
                    {
                        return new EngineCache(
                            new InMemoryArtifactContentCache(),
                            new InMemoryTwoPhaseFingerprintStore());
                    };
            }

            return engine;
        }

        /// <summary>
        /// Creates a default configuration
        /// </summary>
        public static CommandLineConfiguration CreateDefault(PathTable pathTable, string configFilePath, TempFileStorage tempStorage)
        {
            var paths = new Paths(pathTable);

            var configFile = paths.CreateAbsolutePath(configFilePath);

            var result = GetDefaultForTesting(pathTable, configFile);
            result.Layout.ObjectDirectory = paths.CreateAbsolutePath(tempStorage.GetUniqueDirectory());
            result.Layout.CacheDirectory = paths.CreateAbsolutePath(tempStorage.GetUniqueDirectory());

            return result;
        }

        /// <summary>
        /// Creates a default configuration
        /// </summary>
        public static CommandLineConfiguration CreateDefaultForXml(PathTable pathTable, AbsolutePath rootPath)
        {
            var paths = new Paths(pathTable);

            var configFile = paths.CreateAbsolutePath(rootPath, "config.dc");
            return GetDefaultForTesting(pathTable, configFile);
        }

        /// <summary>
        /// Creates a default configuration
        /// </summary>
        public static CommandLineConfiguration CreateDefaultForScript(PathTable pathTable, AbsolutePath rootPath)
        {
            var paths = new Paths(pathTable);

            var configFile = paths.CreateAbsolutePath(rootPath, Names.ConfigDsc);
            return GetDefaultForTesting(pathTable, configFile);
        }

        /// <summary>
        /// Creates the default test configuration with the test run's sandbox kind (see <see cref="TestSandboxKind"/>).
        /// </summary>
        private static CommandLineConfiguration GetDefaultForTesting(PathTable pathTable, AbsolutePath configFile)
        {
            var result = ConfigurationHelpers.GetDefaultForTesting(pathTable, configFile);
            result.Sandbox.UnsafeSandboxConfigurationMutable.SandboxKind = TestSandboxKind.Resolve(result.Sandbox.UnsafeSandboxConfigurationMutable.SandboxKind);
            return result;
        }
    }
}
