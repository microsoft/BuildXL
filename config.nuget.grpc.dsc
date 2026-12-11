// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

// Ideally these are same version, but ProtoBuf has a newer patch version.
const protoVersion = "3.30.2";
const protoToolsVersion = "3.24.1";

const grpcNetVersion = "2.71.0";
const grpcCoreVersion = "2.71.0";

export const pkgs = [
    // grpc
    { id: "Grpc.Net.Client", version: grpcNetVersion }, 
    { id: "Grpc.Net.Client.Web", version: grpcNetVersion},  
    { id: "Grpc.Net.ClientFactory", version: grpcNetVersion },  
    { id: "Grpc.Net.Common", version: grpcNetVersion},
    { id: "Grpc.AspNetCore.Server.ClientFactory", version: grpcNetVersion},
    { id: "Grpc.AspNetCore.Server", version: grpcNetVersion},
    { id: "Grpc.AspNetCore", version: grpcNetVersion},
    // grpc.net 2.71.0 has a dependency on System.Net.Http.WinHttpHandler
    { id: "System.Net.Http.WinHttpHandler", version: "8.0.0"},

    { id: "Grpc.Core", version: "2.46.6" },
    { id: "Grpc.Core.Api", version: grpcCoreVersion },
    // 2.84.0 adds universal macOS generators that run natively on Apple Silicon.
    { id: "Grpc.Tools", version: "2.84.0" },

    // protobuf
    { id: "Google.Protobuf", version: protoVersion },
    { id: "Google.Protobuf.Tools", version: protoToolsVersion },

    // protobuf-net
    { id: "protobuf-net.Core", version: "3.0.101" },
    { id: "protobuf-net", version: "3.0.101" },
    { id: "protobuf-net.Grpc", version: "1.0.152" },
    { id: "protobuf-net.Grpc.Native", version: "1.0.152" },
    { id: "protobuf-net.Grpc.AspNetCore", version: "1.0.152" },

    { id: "System.ServiceModel.Http", version: "4.10.0" },
    { id: "System.ServiceModel.Primitives", version: "4.10.0" },
    { id: "System.Private.ServiceModel", version: "4.10.0" },
    { id: "Microsoft.Extensions.ObjectPool", version: "10.0.9" },

    { id: "Microsoft.Extensions.Hosting.Abstractions", version: "10.0.16" },
    { id: "Microsoft.Extensions.FileProviders.Abstractions", version: "10.0.16" },
];
