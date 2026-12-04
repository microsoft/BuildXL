# Working with the MSBuild resolver

The MSBuild resolver is a supported BuildXL frontend for building MSBuild-based repositories. It uses the MSBuild static graph API
to create a project graph that BuildXL translates into a pip graph. Each pip executes MSBuild on a project instance. Other frontends
can consume the project outputs through [named exports or the built-in `all` export](#exposing-the-outputs-of-the-build), and
MSBuild projects can use the outputs of other frontends through [additional dependencies](#consuming-the-outputs-of-other-resolvers).

The MSBuild resolver is supported on Windows and Linux. It is currently unavailable on macOS.

## The basics

Building a MSBuild-based repository using BuildXL is typically as simple as adding a MSBuild resolver (a frontend instance) 
in the BuildXL configuration file, `config.dsc`, that specifies where to find the entry point of the build, and this entry point can
be the root of the repository:
```typescript
config({
    resolvers: [
        {
            kind: "MsBuild",
            root: d`.`,
            moduleName: "HelloWorld",
        }
    ]
});
```
The `kind` property specifies that the resolver is a MSBuild resolver. The root of the MSBuild build is specified as 
the directory where `config.dsc` is located. BuildXL will try to find files in that directory whose extension ending
with `proj` or `sln`. The MSBuild portion built by the resolver
is considered as a single BuildXL module, and the `moduleName` property specifies the module name.

## Exposing the outputs of the build

Other frontends can consume the outputs of the project instances built by the MSBuild resolver. For example, a DScript resolver can upload them to
a drop concurrently with the build, benefiting from the caching and distribution capabilities of BuildXL. The MSBuild resolver exposes these outputs as *exports*,
values that other frontends can import. An export only references the outputs of the pips that build the project instances: it does not upload files, run tests or
look at the local output folder.

The resolver always exposes the built-in `all` export, with all the project instances scheduled by the build. Additional exports, which select a subset of the projects,
can be defined with the `exports` setting:
```typescript
config({
    resolvers: [
        {
            kind: "MsBuild",
            root: d`.`,
            moduleName: "HelloWorld",
            exports: [
                { symbolName: "product", content: ["Foo"] },
                { symbolName: "libraries", content: [{ projectPathRegex: "^src/libs/", targetRegex: "^Build$" }] },
            ]
        }
    ]
});
```
Each element of `content` selects project instances, and it can be:
- A project name, that is, the file name of the project without its extension (e.g. `"Foo"` for `Foo.csproj`). All the instances of the projects with that name are selected, regardless
of the targets they execute. Names are matched case insensitively.
- `{ projectName, targets }`. The instances of the projects with that name that execute any of the given targets.
- `{ projectNameRegex, projectPathRegex, targetRegex }`. Regular expressions matched against the project name, the path of the project relative to `rootTraversal`, which defaults to `root` (using `/` as the path separator)
and the targets executed by the project instance. All the specified regular expressions have to match, and at least one of `projectNameRegex` and `projectPathRegex` is required.
Like names, regular expressions are matched case insensitively.

A selector that does not match any project fails the build, unless the export specifies `allowEmpty: true`. `all` and `qualifier` are reserved names and cannot be used as the symbol name of an export.

### The exported value

Every export has type `Map<Path, MsBuildProjectInstance[]>`. The key is the (absolute) path of a project file, and the value lists the scheduled instances of that project. There can be
several of them: one for each qualifier, or one for each inner build of a multi-targeting project. For example, ``build.product.get(p`src/product/Foo.csproj`)``
returns the instances of that project only, even if other directories contain projects with the same name. As with any DScript path literal, ``p`src/product/Foo.csproj` ``
is resolved relative to the directory of the spec that contains it, not relative to the root of the resolver.
```typescript
interface MsBuildProjectInstance {
    name: string;                              // The project name
    path: Path;                                // The path of the project file
    requestedQualifier: Map<string, string>;   // The qualifier this instance was scheduled for, as MSBuild global properties
    globalProperties: Map<string, string>;     // All the global properties of the instance
    targets: string[];                         // The targets executed by the instance
    outputs: TransformerExecuteResult;         // The outputs of the pip that builds the instance
}
```
MSBuild distinguishes project instances by their global properties, which include the qualifier. Exports are not qualifier dependent: they contain the instances of all
the qualifiers requested for the build, and each instance is labeled with the qualifier it was scheduled for (`requestedQualifier`), so consumers can tell them apart. Exports do not schedule anything on their own:
they reference what the build already schedules. Keys of `requestedQualifier` and `globalProperties` are case insensitive, as MSBuild global property names are.

### Example: uploading the outputs to a drop

A DScript resolver next to the MSBuild one can import an export and upload the outputs with `Sdk.Drop`. Since the upload only depends on the pips of the selected projects, it can start as soon
as those pips are done instead of waiting for the whole build, and it benefits from the cache:
```typescript
import * as Drop from "Sdk.Drop";
import * as build from "HelloWorld";

// dropConfig and dropOperationArguments are defined as described by Sdk.Drop
const create = Drop.runner.createDrop(dropConfig);

// Only the instances built for the release qualifier
const release = build.all.values().mapMany(instances => instances).filter(instance => instance.requestedQualifier.get("configuration") === "release");

const directories = release.mapMany(instance => instance.outputs.getOutputDirectories().map(directory => <Drop.DirectoryInfo>{
    dropPath: r`${instance.name}`,
    directory: directory,
    // Only what the project put under a 'bin' folder, not its intermediate files under 'obj'
    contentFilter: "(\\G|[\\\\/])bin[\\\\/]",
    applyContentFilterToRelativePath: true,
}));

Drop.runner.addDirectoriesToDrop(create, dropOperationArguments, directories);
```
The output directory of a project instance is a shared opaque directory rooted at the root of the resolver, which contains everything that project instance wrote,
including intermediate files under `obj`. Use `contentFilter` and `relativePathReplacementArguments` in `Drop.DirectoryInfo` to choose which of those files are uploaded
and where they are placed. With `applyContentFilterToRelativePath`, the filter is matched against the path relative to the directory, and `\G` matches its beginning.

For details on DScript, see [DScript](../DScript/Main.md).

## Consuming the outputs of other resolvers

An MSBuild project can read files or directories that another resolver produces, such as a bundle built by a JavaScript resolver or a file written by a DScript resolver.
Declare them with `additionalDependencies` and they become inputs of the projects that read them. BuildXL builds the producer first (or restores its outputs from the cache),
and runs the project again only when those inputs change:
```typescript
config({
    resolvers: [
        {
            kind: "DScript",
            modules: [{ moduleName: "Generator", projects: [f`generator.dsc`] }]
        },
        {
            kind: "MsBuild",
            root: d`.`,
            moduleName: "App",
            additionalDependencies: [
                {
                    dependencies: [{ expression: "importFrom('Generator').bundle" }],
                    dependents: ["WebApp"]
                }
            ]
        }
    ]
});
```
Each entry makes every project in `dependents` depend on every item in `dependencies`:
- `dependencies` are files or static directories.
  - A value defined in another module is a lazy expression: `{ expression: "importFrom('Module').value" }`. The expression is evaluated without a qualifier
    and produces a file, a directory or an array of them, such as the exports of a JavaScript resolver. If it produces `undefined`, it is ignored and a warning is logged.
  - A file can also be listed directly: ``f`data.txt` ``.
- `dependents` select projects with the same [selectors](#exposing-the-outputs-of-the-build) as exports. Projects that are not selected are not affected.

A dependency cannot use, directly or through other modules, an export of the same MSBuild resolver. Today such a build stops making progress instead of failing with an error.

The inputs only apply while a project executes. A file that MSBuild needs to *evaluate* the project graph, such as an imported `.props` file, must already exist when the build starts, so it cannot be one of the dependencies.

## More resolver settings

The MSBuild resolver has plenty of settings. In what follows, we will explain some of them that are commonly used. The complete settings
can be found at [Prelude.Configuration.Resolvers.dsc](../../../../Public/Sdk/Public/Prelude/Prelude.Configuration.Resolvers.dsc).

*msBuildSearchLocations*. This property specifies the directories to search for MSBuild toolset. When not specified, the location
is determined using [Microsoft build locator](https://github.com/Microsoft/MSBuildLocator).

*msBuildRuntime*. This property selects the MSBuild runtime: `"FullFramework"` for .NET Framework MSBuild or
`"DotNetCore"` for MSBuild shipped with a .NET SDK.

*fileNameEntryPoints*. This property specifies the relative paths from the root to the projects or solutions to start parsing the MSBuild repository.

*initialTargets*. This property specifies targets to execute on the entry point project. If not provided, the default targets are used.

*environment*. This property specifies the environment variables available for building all projects. 
If it is undefined, then the current process' environment is made available for building all projects.
It is always advised to explicitly specify these environment variables to avoid cache misses due to churn of environment variable values.

*globalProperties*. Similar to building with MSBuild, the MSBuild frontend of BuildXL allows for specifying additional global properties.

*logVerbosity*. This option controls the logging verbosity of MSBuild. It is an enum that has the same set of values as the ones offered by MSBuild.

*enableBinLogTracing*. This option enables binlog tracing in MSBuild, and the `msbuild.binlog` file is going to be placed in the log directory.

*enableAzureDevOpsTestResultsPublishing*. Defaults to `false`. Set to `true` to forward `##vso[results.publish ...]` commands
from project output to the executing machine's console, including on distributed workers. Only indentation or an MSBuild numeric
prefix (such as `1>` or `1:2>`) may precede the command. The test target must create the result files and emit the command, and an
Azure Pipelines agent on that machine must capture the console output. Other Azure DevOps commands are not forwarded.
This option affects the process fingerprint. Publishing commands are not replayed on cache hits.

*enableTransitiveProjectReferences*. This option allows projects to access the transitive closure of its references. Enabling this option
can affect build performance, particularly in distributed builds where all possible inputs must be available before a project is
executed. Some MSBuild repositories rely on this behavior.

*useLegacyProjectIsolation*. When enabled, MSBuild builds each project in legacy mode, relying on SDK conventions to respect project
boundaries and avoid building dependencies. To avoid overbuilds, BuildXL merges inner and outer projects when using legacy project
isolation. See [ProjectInterpretation.cs](https://github.com/dotnet/msbuild/blob/main/src/Build/Graph/ProjectInterpretation.cs)
for more details.

*allowProjectsToNotSpecifyTargetProtocol*. This option allows projects to not specify their target protocol. In such a case default targets will be
used as heuristics.

*exports*. This option defines the values that the resolver exposes to other frontends, besides the built-in `all` one. See [Exposing the outputs of the build](#exposing-the-outputs-of-the-build).

*additionalDependencies*. This option makes files or directories produced by other resolvers inputs of the selected projects. See [Consuming the outputs of other resolvers](#consuming-the-outputs-of-other-resolvers).

A more complete example of a MSBuild resolver is as follows:

```typescript
config({
    resolvers: [
        {
            kind: "MsBuild",
            root: d`.`,
            fileNameEntryPoints: [r`HelloWorld.csproj`],
            moduleName: "HelloWorld",
            environment: Map.empty<string, string>().addRange(
                ["Env1", "Val1"],
                ["Env2", "Val2"])
            globalProperties: Map.empty<string, string>().addRange(
                ["Configuration", "Release"],
                ["Platform",      "x64"]),
            logVerbosity: "minimal",
            enableBinLogTracing: true
        },
    ]
)
```

## Design and implementation

The MSBuild frontend relies on the [MSBuild static graph API](https://github.com/dotnet/msbuild/blob/main/documentation/specs/static-graph.md)
to create a project graph. During the [graph construction phase](../../CoreConcepts.md), BuildXL launches a graph-builder tool to
build the MSBuild project graph, as shown below:

![MSBuild frontend](Images/MSBuildFrontEnd.png)

The graph-builder tool runs in a sandbox so BuildXL can monitor file accesses and use them for caching. BuildXL does not need to
reconstruct the MSBuild graph when nothing has changed. After graph construction, BuildXL translates the project graph into a pip
graph whose pips execute in dependency order during the [execution phase](../../CoreConcepts.md).

## Examples

- [Building a simple Hello World C# project](./Walkthrough-Building-CSProj.md)
- [Building a simple Hello World VCX project](./Walkthrough-Building-VCXProj.md)
- [Building a hybrid MSBuild and DScript projects](./Walkthrough-Building-Hybrid.md)
