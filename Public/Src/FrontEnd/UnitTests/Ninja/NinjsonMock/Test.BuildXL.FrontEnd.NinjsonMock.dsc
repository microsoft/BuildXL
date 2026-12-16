// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Test.Ninja.NinjsonMock {
    export declare const qualifier: BuildXLSdk.DefaultQualifier;

    @@public
    export const exe = BuildXLSdk.executable({
        assemblyName: "Test.BuildXL.FrontEnd.NinjsonMock",
        sources: globR(d`.`, "*.cs"),
    });
}
