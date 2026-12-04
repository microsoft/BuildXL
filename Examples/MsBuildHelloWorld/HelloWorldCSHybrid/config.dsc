config({
    resolvers: [
        {
            kind: "MsBuild",
            root: d`.`,
            moduleName: "HelloWorldCS",
            // Exposes the outputs of the Hello project (Hello.csproj) to the DScript resolver below
            exports: [{symbolName: "hello", content: ["Hello"]}]
        },
        {
            kind: "DScript",
            modules: [{moduleName: "MyModule", projects: [f`project.dsc`]}]
        }
    ]
});