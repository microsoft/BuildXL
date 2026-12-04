import {Artifact, Cmd, Transformer} from "Sdk.Transformers";

const cmdTool: Transformer.ToolDefinition = {
    exe: f`${Environment.getPathValue("ComSpec")}`,
    dependsOnWindowsDirectories: true,
    untrackedDirectoryScopes: [
        d`${Environment.getPathValue("SystemRoot")}`
    ]
};

function getCmdToolDefinition(): Transformer.ToolDefinition {
    return {
        exe: f`${Environment.getPathValue("ComSpec")}`,
        dependsOnWindowsDirectories: true,
        untrackedDirectoryScopes: [
            d`${Environment.getPathValue("SystemRoot")}`
        ]
    };
}

function build() {
    Transformer.execute({
        tool: cmdTool,
        workingDirectory: d`.`,
        arguments: [
            Cmd.argument("/d"),
            Cmd.argument("/c"),
            Cmd.argument(Artifact.input(f`copy.cmd`)),
        ],
        outputs: [{ kind: "shared", directory: d`.` }],
        // Reference to the result of building Hello.csproj in the MSBuild resolver.
        //
        // The reference starts with importing the module, i.e., HelloWorldCS, and the 'hello' value that the MSBuild resolver
        // exposes in config.dsc. The value is a map from the path of a project file to the instances of that project. Each instance
        // exposes the outputs of building it, which are the static directories where the outputs of building the project using MSBuild are located.
        dependencies: importFrom("HelloWorldCS").hello.get(p`Hello.csproj`)
            .mapMany(instance => instance.outputs.getOutputDirectories())
    });
}

@@public
export const result = build();