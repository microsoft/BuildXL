// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.ContractsLight;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BuildXL.FrontEnd.Script.Util;
using BuildXL.FrontEnd.Script.Values;
using BuildXL.FrontEnd.Workspaces.Core;
using BuildXL.Utilities.Core;
using BuildXL.Utilities.Configuration;
using BuildXL.Utilities.Configuration.Mutable;
using Test.BuildXL.TestUtilities.Xunit;
using Xunit;
using static Test.BuildXL.TestUtilities.Xunit.XunitBuildXLTest;
using LineInfo = TypeScript.Net.Utilities.LineInfo;

namespace Test.BuildXL.Utilities
{
    /// <summary>
    /// Makes sure all the Bits are in the right places.
    /// </summary>
    public class ConstructorTests
    {
        /// <summary>
        /// This test validates that the copy-constructor of the configuration class properly copies all the values
        /// </summary>
        [Fact]
        public void CloneConstructorWithBooleanTrue()
        {
            ValidateConfigurationCopyConstructor(booleanDefault: true);

            // Since some boolean values only have two states, it is difficult to pick a value that can be distinguished from
            // the default value. I.e. picking true would catch the default of some and would miss a copy. Same for false.
            // Other types don't have the issue since a unique value i.e., 'x:\testPath' or "testString" that distinguishes from the default value
            // is trivial for other types. Even integer 123 is okay :)
            // Therefore we are just running the code twice. Once with all booleans set to true, ones to false.
            ValidateConfigurationCopyConstructor(booleanDefault: false);
        }

        /// <summary>
        /// The configuration test above only instantiates source resolvers, so this test validates that the copy-constructor of
        /// every known resolver kind properly copies and remaps all the values, as a partial graph reload relies on it.
        /// </summary>
        [Theory]
        [MemberData(nameof(KnownResolverKinds))]
        public void CloneResolverSettings(string resolverKind)
        {
            // Pick a different case of each union in every run, until all the cases of the largest union have been picked.
            int largestUnionCaseCount = 1;
            for (int unionCase = 0; unionCase < largestUnionCaseCount; unionCase++)
            {
                var selector = new UnionCaseSelector(unionCase);
                ValidateResolverSettingsCopyConstructor(resolverKind, booleanDefault: unionCase % 2 == 0, selector);
                largestUnionCaseCount = Math.Max(largestUnionCaseCount, selector.LargestUnionCaseCount);
            }
        }

        /// <nodoc />
        public static IEnumerable<object[]> KnownResolverKinds() => KnownResolverKind.KnownResolvers.Select(kind => new object[] { kind });

        private static void ValidateConfigurationCopyConstructor(bool booleanDefault)
        {
            var context = BuildXLContext.CreateInstanceForTesting();

            // Use the first union case in one run and the last case in the other, so that both are copied and compared.
            var initialInstance = (CommandLineConfiguration)CreateInstance(context, typeof(CommandLineConfiguration), booleanDefault, new UnionCaseSelector(booleanDefault ? 0 : int.MaxValue));

            var remapper = CreateRemapper(context, out var pathRemapper);
            var clone = new CommandLineConfiguration(initialInstance, pathRemapper);

            ValidateEqual(context, typeof(CommandLineConfiguration), initialInstance, clone, "configuration", remapper);
        }

        private static void ValidateResolverSettingsCopyConstructor(string resolverKind, bool booleanDefault, UnionCaseSelector unionCase)
        {
            var context = BuildXLContext.CreateInstanceForTesting();
            var resolverType = ConfigurationConverter.FindImplementationType(
                typeof(IResolverSettings),
                ObjectLiteral.Create(new List<Binding>(), default(LineInfo), AbsolutePath.Invalid),
                () => resolverKind);
            var initialInstance = (IResolverSettings)CreateInstance(context, resolverType, booleanDefault, unionCase);

            var remapper = CreateRemapper(context, out var pathRemapper);
            var clone = ResolverSettings.CreateFromTemplate(initialInstance, pathRemapper);

            XAssert.IsTrue(resolverType.IsInstanceOfType(clone), $"Resolver kind '{resolverKind}' is cloned into unexpected type {clone.GetType()}");
            ValidateEqual(context, resolverType, initialInstance, clone, resolverKind, remapper);
        }

        private static Remapper CreateRemapper(BuildXLContext context, out PathRemapper pathRemapper)
        {
            string from = A("x");
            string to = A("y");

            // Offset the destination path, string and symbol tables, so that an ID copied without remapping
            // doesn't resolve to the expected value just because both tables assigned it the same index.
            var targetPathTable = new PathTable();
            AbsolutePath.Create(targetPathTable, A("z", nameof(targetPathTable)));
            var targetSymbolTable = new SymbolTable(targetPathTable.StringTable);
            FullSymbol.Create(targetSymbolTable, "offset." + nameof(targetSymbolTable));

            var remapper = new Remapper(targetPathTable, targetSymbolTable, p => p.Replace(from, to), a => a + "_");
            pathRemapper = new PathRemapper(
                context.PathTable,
                remapper.PathTable,
                pathStringRemapper: remapper.PathStringRemapper,
                pathAtomStringRemapper: remapper.PathAtomStringRemapper,
                oldSymbolTable: context.SymbolTable,
                newSymbolTable: remapper.SymbolTable);
            return remapper;
        }

        private static void PopulateObject(BuildXLContext context, Type type, object instance, bool booleanDefault, UnionCaseSelector unionCase)
        {
            XAssert.IsTrue(type.GetTypeInfo().IsClass);

            foreach (var property in type.GetTypeInfo().GetProperties())
            {
                if (!property.GetGetMethod().IsStatic && property.GetSetMethod() != null)
                {
                    var newValue = CreateInstance(context, property.PropertyType, booleanDefault, unionCase);
                    property.SetValue(instance, newValue);
                }
            }
        }

        private static object CreateInstance(BuildXLContext context, Type type, bool booleanDefault, UnionCaseSelector unionCase)
        {
            string path = A("x", "path");
            type = GetNonNullableType(type);

            if (type == typeof(bool))
            {
                return booleanDefault;
            }

            if (type == typeof(double))
            {
                return (double)0.23423;
            }

            if (type == typeof(byte))
            {
                return (byte)123;
            }

            if (type == typeof(sbyte))
            {
                return (sbyte)123;
            }

            if (type == typeof(short))
            {
                return (short)123;
            }

            if (type == typeof(ushort))
            {
                return (ushort)123;
            }

            if (type == typeof(int))
            {
                return 123;
            }

            if (type == typeof(uint))
            {
                return (uint)123;
            }

            if (type == typeof(long))
            {
                return (long)123;
            }

            if (type == typeof(ulong))
            {
                return (ulong)123;
            }

            if (type == typeof(string))
            {
                return "nonDefaultString";
            }

            if (type == typeof(TimeSpan))
            {
                return TimeSpan.FromSeconds(1);
            }

            if (type == typeof(ModuleId))
            {
                return ModuleId.UnsafeCreate(123);
            }

            if (type == typeof(LocationData))
            {
                return new LocationData(AbsolutePath.Create(context.PathTable, path), 12, 23);
            }

            if (type == typeof(AbsolutePath))
            {
                return AbsolutePath.Create(context.PathTable, path);
            }

            if (type == typeof(RelativePath))
            {
                string relativePath = R("rel1", "dir1", "path");
                return RelativePath.Create(context.StringTable, relativePath);
            }

            if (type == typeof(FileArtifact))
            {
                return FileArtifact.CreateSourceFile(AbsolutePath.Create(context.PathTable, path));
            }

            if (type == typeof(DirectoryArtifact))
            {
                return new DirectoryArtifact(AbsolutePath.Create(context.PathTable, path), partialSealId: 123, isSharedOpaque: booleanDefault);
            }

            if (type == typeof(PathAtom))
            {
                return PathAtom.Create(context.StringTable, "atom");
            }

            if (type == typeof(FullSymbol))
            {
                return FullSymbol.Create(context.SymbolTable, "full.symbol");
            }

            if (type == typeof(global::BuildXL.Utilities.Core.LineInfo))
            {
                return new global::BuildXL.Utilities.Core.LineInfo(1, 1);
            }

            if (type == typeof(global::BuildXL.Utilities.Configuration.EngineDumpTrigger))
            {
                return new global::BuildXL.Utilities.Configuration.EngineDumpTrigger(
                    global::BuildXL.Utilities.Configuration.EngineDumpTriggerKind.MemoryMb, 8000);
            }

            if (type == typeof(global::BuildXL.Utilities.UnitValue))
            {
                return global::BuildXL.Utilities.UnitValue.Unit;
            }

            if (type.GetTypeInfo().IsEnum)
            {
                bool first = true;
                foreach (var value in Enum.GetValues(type))
                {
                    if (!first)
                    {
                        return value;
                    }

                    first = false;
                }

                XAssert.Fail($"Enum {type.FullName} doesn't have more than one value, so can't pick the second one.");
            }

            if (type.GetTypeInfo().IsGenericType)
            {
                var generic = type.GetGenericTypeDefinition();

                if (generic == typeof(IReadOnlyList<>))
                {
                    // Treat IReadOnlyList as if it was List
                    type = typeof(List<>).MakeGenericType(type.GenericTypeArguments[0]);
                    generic = type.GetGenericTypeDefinition();
                }

                if (generic == typeof(List<>))
                {
                    var newList = (IList)Activator.CreateInstance(type);
                    newList.Add(CreateInstance(context, type.GenericTypeArguments[0], booleanDefault, unionCase));
                    return newList;
                }

                if (generic == typeof(IReadOnlyDictionary<,>))
                {
                    // Treat IReadOnlyList as if it was List
                    type = typeof(Dictionary<,>).MakeGenericType(type.GenericTypeArguments[0], type.GenericTypeArguments[1]);
                    generic = type.GetGenericTypeDefinition();
                }

                if (generic == typeof(Dictionary<,>))
                {
                    var newDictionary = (IDictionary)Activator.CreateInstance(type);
                    newDictionary.Add(
                        CreateInstance(context, type.GenericTypeArguments[0], booleanDefault, unionCase),
                        CreateInstance(context, type.GenericTypeArguments[1], booleanDefault, unionCase));
                    return newDictionary;
                }

                if (generic == typeof(ValueTuple<,>))
                {
                    var newTuple = Activator.CreateInstance(type);

                    // In ValueTuple classes, the first 7 values are accessible via Item1-Item7 fields.
                    // The tuple field names (named tuples) aren't part of runtime representation.
                    type.GetField("Item1").SetValue(newTuple, CreateInstance(context, type.GenericTypeArguments[0], booleanDefault, unionCase));
                    type.GetField("Item2").SetValue(newTuple, CreateInstance(context, type.GenericTypeArguments[1], booleanDefault, unionCase));

                    return newTuple;
                }
            }

            if (type.GetTypeInfo().IsInterface)
            {
                // Treat interfaces as if it was the mutable class
                type = ConfigurationConverter.FindImplementationType(
                    type,
                    ObjectLiteral.Create(new List<Binding>(), default(LineInfo), AbsolutePath.Invalid),

                    // Return a SourceResolver to instantiate
                    () => "SourceResolver");
            }

            if (typeof(global::BuildXL.Utilities.Configuration.DiscriminatingUnion).IsAssignableFrom(type))
            {
                var union = (global::BuildXL.Utilities.Configuration.DiscriminatingUnion)Activator.CreateInstance(type);

                // Each run picks a different case (clamped to the last one), so that every case is copied and compared across runs.
                // Values nested in the chosen case use the next case, so that recursive unions such as EnvironmentData terminate.
                var caseType = unionCase.Select(union.GetAllowedTypes().ToArray());
                XAssert.IsTrue(union.TrySetValue(CreateInstance(context, caseType, booleanDefault, unionCase.Next())));
                return union;
            }

            if (type.GetTypeInfo().IsClass)
            {
                var instance = Activator.CreateInstance(type);
                PopulateObject(context, type, instance, booleanDefault, unionCase);
                return instance;
            }

            XAssert.Fail($"Don't know how to create objects for this type: {type.FullName}.");
            return null;
        }

        private static Type GetNonNullableType(Type type)
        {
            Type underlyingType = Nullable.GetUnderlyingType(type);

            if (underlyingType != null)
            {
                type = underlyingType;
            }

            return type;
        }

        /// <summary>
        /// Selects the case to populate each union with, and records the number of cases of the largest union it was used for.
        /// </summary>
        private sealed class UnionCaseSelector
        {
            private readonly int m_index;
            private readonly StrongBox<int> m_largestUnionCaseCount;

            public UnionCaseSelector(int index) : this(index, new StrongBox<int>(0))
            {
            }

            private UnionCaseSelector(int index, StrongBox<int> largestUnionCaseCount)
            {
                m_index = index;
                m_largestUnionCaseCount = largestUnionCaseCount;
            }

            public int LargestUnionCaseCount => m_largestUnionCaseCount.Value;

            /// <summary>
            /// Returns the case at this selector's index, clamped to the last case.
            /// </summary>
            public Type Select(Type[] caseTypes)
            {
                m_largestUnionCaseCount.Value = Math.Max(m_largestUnionCaseCount.Value, caseTypes.Length);
                return caseTypes[Math.Min(m_index, caseTypes.Length - 1)];
            }

            /// <summary>
            /// Returns a selector for the next case, sharing the record of the largest union.
            /// </summary>
            public UnionCaseSelector Next() => new UnionCaseSelector(m_index == int.MaxValue ? m_index : m_index + 1, m_largestUnionCaseCount);
        }

        public class Remapper
        {
            public readonly PathTable PathTable;
            public readonly SymbolTable SymbolTable;
            public readonly Func<string, string> PathStringRemapper;
            public readonly Func<string, string> PathAtomStringRemapper;

            public Remapper(PathTable pathTable, SymbolTable symbolTable, Func<string, string> pathStringRemapper, Func<string, string> pathAtomStringRemapper)
            {
                Contract.Requires(pathTable != null);
                Contract.Requires(symbolTable != null);

                PathTable = pathTable;
                SymbolTable = symbolTable;
                PathStringRemapper = pathStringRemapper;
                PathAtomStringRemapper = pathAtomStringRemapper;
            }
        }

        // These mutable properties have no counterpart on the configuration interfaces, so a template can't provide them.
#pragma warning disable CS0612 // InCloudBuild is obsolete
        private static readonly HashSet<(Type, string)> s_propertiesNotCopiedFromTemplate = new HashSet<(Type, string)>
        {
            (typeof(ConfigurationImpl), nameof(ConfigurationImpl.InCloudBuild)),
            (typeof(FrontEndConfiguration), nameof(FrontEndConfiguration.MaxLoopIterations)),
            (typeof(LoggingConfiguration), nameof(LoggingConfiguration.OptimizeWarningOrErrorAnnotationsForAzureDevOps)),
            (typeof(ScheduleConfiguration), nameof(ScheduleConfiguration.EnableEmptyingWorkingSet)),
            (typeof(ScheduleConfiguration), nameof(ScheduleConfiguration.MinimumWorkers)),
        };
#pragma warning restore CS0612

        private static void ValidateEqualMembers(BuildXLContext context, Type type, object expected, object actual, string objPath, Remapper remapper)
        {
            XAssert.IsTrue(type.GetTypeInfo().IsClass);

            foreach (var property in type.GetTypeInfo().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (s_propertiesNotCopiedFromTemplate.Contains((property.DeclaringType, property.Name)))
                {
                    continue;
                }

                var expectedProperty = property.GetValue(expected);
                var actualProperty = property.GetValue(actual);
                ValidateEqual(context, property.PropertyType, expectedProperty, actualProperty, objPath + "." + property.Name, remapper);
            }
        }

        private static void ValidateEqual(BuildXLContext context, Type type, object expected, object actual, string objPath, Remapper remapper)
        {
            type = GetNonNullableType(type);

            if (expected == null || actual == null)
            {
                XAssert.IsTrue(expected == null && actual == null, $"One of the values is null, the other isn't for objPath: {objPath}");
                return;
            }

            if (type == typeof(bool))
            {
                XAssert.AreEqual((bool)expected, (bool)actual, $"{nameof(Boolean)} values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(int) || type == typeof(short) || type == typeof(sbyte) || type == typeof(long))
            {
                XAssert.AreEqual(
                    Convert.ToInt64(expected),
                    Convert.ToInt64(actual),
                    $"Numeric values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(uint) || type == typeof(ushort) || type == typeof(byte) || type == typeof(ulong))
            {
                XAssert.AreEqual(
                    Convert.ToUInt64(expected),
                    Convert.ToUInt64(actual),
                    $"Numeric values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(double))
            {
                XAssert.AreEqual(
                    Convert.ToDouble(expected),
                    Convert.ToDouble(actual),
                    $"Numeric values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(string))
            {
                XAssert.AreEqual((string)expected, (string)actual, $"{nameof(String)} values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(ModuleId))
            {
                XAssert.AreEqual(
                    (ModuleId)expected,
                    (ModuleId)actual,
                    $"{nameof(ModuleId)} id values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(LocationData))
            {
                AssertEqualLocationData(context, objPath, remapper, (LocationData)expected, (LocationData)actual);
                return;
            }

            if (type == typeof(RelativePath))
            {
                AssertEqualRelativePaths(context, objPath, remapper, (RelativePath)expected, (RelativePath)actual);
                return;
            }

            if (type == typeof(AbsolutePath))
            {
                AssertEqualAbsolutePaths(context, objPath, remapper, (AbsolutePath)expected, (AbsolutePath)actual);
                return;
            }

            if (type == typeof(FileArtifact))
            {
                AssertEqualFileArtifacts(context, objPath, remapper, (FileArtifact)expected, (FileArtifact)actual);
                return;
            }

            if (type == typeof(DirectoryArtifact))
            {
                var expectedDirectory = (DirectoryArtifact)expected;
                var actualDirectory = (DirectoryArtifact)actual;
                AssertEqualAbsolutePaths(context, objPath, remapper, expectedDirectory.Path, actualDirectory.Path);
                XAssert.AreEqual(expectedDirectory.PartialSealId, actualDirectory.PartialSealId, $"{nameof(DirectoryArtifact)} seal ids don't match for objPath: {objPath}");
                XAssert.AreEqual(expectedDirectory.IsSharedOpaque, actualDirectory.IsSharedOpaque, $"{nameof(DirectoryArtifact)} kinds don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(PathAtom))
            {
                AssertEqualPathAtoms(context, objPath, remapper, (PathAtom)expected, (PathAtom)actual);
                return;
            }

            if (type == typeof(FullSymbol))
            {
                var expectedSymbol = (FullSymbol)expected;
                if (!FullSymbol.TryGet(remapper.SymbolTable, expectedSymbol.ToString(context.SymbolTable), out var expectedRemappedSymbol) || expectedRemappedSymbol != (FullSymbol)actual)
                {
                    XAssert.Fail($"{nameof(FullSymbol)} values don't match for objPath: {objPath}. Expected '{expectedSymbol.ToString(context.SymbolTable)}' in the remapped symbol table.");
                }

                return;
            }

            if (type == typeof(SymbolAtom))
            {
                XAssert.AreEqual((SymbolAtom)expected, (SymbolAtom)actual, $"{nameof(SymbolAtom)} values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(global::BuildXL.Utilities.Core.LineInfo))
            {
                XAssert.AreEqual(
                    (global::BuildXL.Utilities.Core.LineInfo)expected,
                    (global::BuildXL.Utilities.Core.LineInfo)actual,
                    $"{nameof(global::BuildXL.Utilities.Core.LineInfo)} values don't match for objPath: {objPath}");
                return;
            }

            if (type == typeof(LineInfo))
            {
                XAssert.AreEqual(
                    (LineInfo)expected,
                    (LineInfo)actual,
                    $"{nameof(LineInfo)} values don't match for objPath: {objPath}");
                return;
            }

            if (type.GetTypeInfo().IsEnum)
            {
                XAssert.AreEqual((Enum)expected, (Enum)actual, $"Enum values don't match for objPath: {objPath}");
                return;
            }

            if (type.GetTypeInfo().IsGenericType)
            {
                var generic = type.GetGenericTypeDefinition();
                if (generic == typeof(List<>) || generic == typeof(IReadOnlyList<>))
                {
                    var expectedList = expected as IList;
                    var actualList = actual as IList;

                    XAssert.IsTrue(expectedList != null && actualList != null, $"Can't compare lists that don't implement {nameof(IList)} for objPath: {objPath}");
                    XAssert.AreEqual(expectedList.Count, actualList.Count, $"Counts of lists don't match for objPath: {objPath}");
                    for (int i = 0; i < expectedList.Count; i++)
                    {
                        ValidateEqual(
                            context,
                            type.GenericTypeArguments[0],
                            expectedList[i],
                            actualList[i],
                            objPath + "[" + i.ToString(CultureInfo.InvariantCulture) + "]",
                            remapper);
                    }

                    return;
                }

                if (generic == typeof(Dictionary<,>) || generic == typeof(IReadOnlyDictionary<,>) || generic == typeof(ConcurrentDictionary<,>))
                {
                    var expectedDictionary = expected as IDictionary;
                    var actualDictionary = actual as IDictionary;

                    XAssert.IsTrue(expectedDictionary != null && actualDictionary != null, $"Can't compare dictionaries that don't implement {nameof(IDictionary)} for objPath: {objPath}");
                    XAssert.AreEqual(expectedDictionary.Count, actualDictionary.Count, $"Counts of dictionaries don't match for objPath: {objPath}");
                    foreach (DictionaryEntry entry in expectedDictionary)
                    {
                        var actualKey = RemapDictionaryKey(context, remapper, entry.Key);
                        XAssert.IsTrue(actualDictionary.Contains(actualKey), $"Key '{entry.Key}' is missing for objPath: {objPath}");
                        ValidateEqual(context, type.GenericTypeArguments[1], entry.Value, actualDictionary[actualKey], objPath + "[" + entry.Key + "]", remapper);
                    }

                    return;
                }

                if (generic == typeof(ValueTuple<,>))
                {
                    ValidateEqual(context, type.GenericTypeArguments[0], type.GetField("Item1").GetValue(expected), type.GetField("Item1").GetValue(actual), objPath + ".Item1", remapper);
                    ValidateEqual(context, type.GenericTypeArguments[1], type.GetField("Item2").GetValue(expected), type.GetField("Item2").GetValue(actual), objPath + ".Item2", remapper);
                    return;
                }
            }

            if (typeof(global::BuildXL.Utilities.Configuration.DiscriminatingUnion).IsAssignableFrom(type))
            {
                var expectedValue = ((global::BuildXL.Utilities.Configuration.DiscriminatingUnion)expected).GetValue();
                var actualValue = ((global::BuildXL.Utilities.Configuration.DiscriminatingUnion)actual).GetValue();
                XAssert.AreEqual(expectedValue?.GetType(), actualValue?.GetType(), $"Union value types don't match for objPath: {objPath}");
                if (expectedValue != null)
                {
                    ValidateEqual(context, expectedValue.GetType(), expectedValue, actualValue, objPath + ".Value", remapper);
                }

                return;
            }

            // Remaining value types, such as TimeSpan, can be compared directly.
            // Types that hold paths or tuples are handled above, because their values depend on the remapping.
            if (type.GetTypeInfo().IsValueType && typeof(IEquatable<>).MakeGenericType(type).IsAssignableFrom(type))
            {
                XAssert.AreEqual(expected, actual, $"{type.Name} values don't match for objPath: {objPath}");
                return;
            }

            if (type.GetTypeInfo().IsInterface)
            {
                var actualType = ConfigurationConverter.FindImplementationType(
                    type,
                    ObjectLiteral.Create(new List<Binding>(), default(LineInfo), AbsolutePath.Invalid),

                    // Note we only create a sourceresolver, so no need to fiddle, just compare with SourceResolver.
                    () => "SourceResolver");
                ValidateEqualMembers(context, actualType, expected, actual, objPath, remapper);
                return;
            }

            if (type.GetTypeInfo().IsClass)
            {
                ValidateEqualMembers(context, type, expected, actual, objPath, remapper);
                return;
            }

            XAssert.Fail($"Don't know how to compare objects of this type '{type}' for objPath: {objPath}");
        }

        private static object RemapDictionaryKey(BuildXLContext context, Remapper remapper, object key)
        {
            if (key is AbsolutePath path && remapper?.PathStringRemapper != null)
            {
                return AbsolutePath.Create(remapper.PathTable, remapper.PathStringRemapper(path.ToString(context.PathTable)));
            }

            return key;
        }

        private static void AssertEqualFileArtifacts(
            BuildXLContext context,
            string objPath,
            Remapper remapper,
            FileArtifact expectedFile,
            FileArtifact actualFile)
        {
            if (remapper != null)
            {
                AssertEqualAbsolutePaths(context, objPath, remapper, expectedFile.Path, actualFile.Path);
                XAssert.AreEqual(
                    expectedFile.RewriteCount,
                    actualFile.RewriteCount,
                    $"{nameof(FileArtifact)} values don't match for objPath: {objPath}");
            }
            else
            {
                XAssert.AreEqual(expectedFile, actualFile, $"{nameof(FileArtifact)} values don't match for objPath: {objPath}");
            }
        }

        private static void AssertEqualPathAtoms(BuildXLContext context, string objPath, Remapper remapper, PathAtom expectedAtom, PathAtom actualAtom)
        {
            if (remapper?.PathAtomStringRemapper != null)
            {
                var expectedAtomString = remapper.PathAtomStringRemapper(expectedAtom.ToString(context.StringTable));
                XAssert.AreEqual(
                    expectedAtomString,
                    actualAtom.ToString(remapper.PathTable.StringTable),
                    $"{nameof(PathAtom)} values don't match for objPath: {objPath}");
            }
            else
            {
                XAssert.AreEqual(expectedAtom, actualAtom, $"{nameof(PathAtom)} values don't match for objPath: {objPath}");
            }
        }

        private static void AssertEqualAbsolutePaths(BuildXLContext context, string objPath, Remapper remapper, AbsolutePath expectedPath, AbsolutePath actualPath)
        {
            if (remapper?.PathStringRemapper != null && expectedPath.IsValid)
            {
                var expectedPathString = remapper.PathStringRemapper(expectedPath.ToString(context.PathTable));

                // Compare handles rather than strings: a path that wasn't remapped belongs to the source path table,
                // and its string in the destination table could still match the expected one.
                if (!AbsolutePath.TryGet(remapper.PathTable, expectedPathString, out var expectedRemappedPath) || expectedRemappedPath != actualPath)
                {
                    XAssert.Fail($"{nameof(AbsolutePath)} values don't match for objPath: {objPath}. Expected '{expectedPathString}' in the remapped path table.");
                }
            }
            else
            {
                XAssert.AreEqual(expectedPath, actualPath, $"{nameof(AbsolutePath)} values don't match for objPath: {objPath}");
            }
        }

        private static void AssertEqualRelativePaths(
            BuildXLContext context,
            string objPath,
            Remapper remapper,
            RelativePath expectedPath,
            RelativePath actualPath)
        {
            if (remapper?.PathAtomStringRemapper != null)
            {
                var expectedAtoms = expectedPath.GetAtoms();
                var actualAtoms = actualPath.GetAtoms();

                XAssert.AreEqual(
                    expectedAtoms.Length,
                    actualAtoms.Length,
                    $"{nameof(AbsolutePath)} values don't match for objPath: {objPath}");

                for (int i = 0; i < expectedAtoms.Length; ++i)
                {
                    AssertEqualPathAtoms(context, objPath, remapper, expectedAtoms[i], actualAtoms[i]);
                }
            }
            else
            {
                XAssert.AreEqual(expectedPath, actualPath, $"{nameof(RelativePath)} values don't match for objPath: {objPath}");
            }
        }

        private static void AssertEqualLocationData(
            BuildXLContext context,
            string objPath,
            Remapper remapper,
            LocationData expectedLocationData,
            LocationData actualLocationData)
        {
            if (remapper?.PathStringRemapper != null)
            {
                AssertEqualAbsolutePaths(context, objPath, remapper, expectedLocationData.Path, actualLocationData.Path);
                XAssert.AreEqual(expectedLocationData.Line, actualLocationData.Line, $"{nameof(LocationData)} values don't match for objPath: {objPath}");
                XAssert.AreEqual(expectedLocationData.Position, actualLocationData.Position, $"{nameof(LocationData)} values don't match for objPath: {objPath}");
            }
            else
            {
                XAssert.AreEqual(expectedLocationData, actualLocationData, $"{nameof(LocationData)} values don't match for objPath: {objPath}");
            }
        }
    }
}
