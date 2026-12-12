// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

import * as BuildXLSdk from "Sdk.BuildXL";
import {Transformer} from "Sdk.Transformers";

namespace StandardSdk.QTest {
    const sdkDirectory = Context.getNewOutputDirectory("QTestSdkTest");
    const sdkModule = Transformer.writeAllText(
        p`${sdkDirectory}/module.config.dsc`,
        "module({ name: 'BuildXL.Tools.QTest', projects: [f`Tool.QTestRunner.dsc`] });");
    const sdkRunner = Transformer.copyFile(
        f`${Context.getMount("SourceRoot").path}/Public/Sdk/Public/Tools/QTest/Tool.QTestRunner.dsc`,
        p`${sdkDirectory}/Tool.QTestRunner.dsc`);
    const sdk = Transformer.sealPartialDirectory(sdkDirectory, [sdkModule, sdkRunner]);

    const deploymentDirectory = Context.getNewOutputDirectory("QTestDeploymentSdkModule");
    const deploymentModule = Transformer.writeAllText(
        p`${deploymentDirectory}/module.config.dsc`,
        "module({ name: 'Sdk.Deployment', projects: [f`definition.dsc`, f`diagnostics.dsc`, f`filesystem.dsc`, f`operations.dsc`] });");
    const deploymentFiles = [
        "definition.dsc",
        "diagnostics.dsc",
        "filesystem.dsc",
        "operations.dsc",
    ].map(fileName =>
        Transformer.copyFile(
            f`${Context.getMount("SourceRoot").path}/Public/Sdk/Public/Deployment/${fileName}`,
            p`${deploymentDirectory}/${fileName}`));
    const deployment = Transformer.sealPartialDirectory(deploymentDirectory, [deploymentModule, ...deploymentFiles]);

    const graphDirectory = Context.getNewOutputDirectory("QTestGraphSdkTest");
    const graphModule = Transformer.writeAllText(
        p`${graphDirectory}/module.config.dsc`,
        "module({ name: 'Sdk.Graph', projects: [f`graphSdk.dsc`] });");
    const graphSdk = Transformer.copyFile(
        f`${Context.getMount("SdkRoot").path}/Graph/graphSdk.dsc`,
        p`${graphDirectory}/graphSdk.dsc`);
    const graph = Transformer.sealPartialDirectory(graphDirectory, [graphModule, graphSdk]);

    export const qTestSdkTest = BuildXLSdk.sdkTest({
        testFiles: [f`Test.QTest.dsc`],
        sdkFolders: [
            sdk,
            graph,
            deployment,
        ],
    });
}
