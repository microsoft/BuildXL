// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

import {Transformer} from "Sdk.Transformers";

namespace Detours.Integration {
    @@public
    export const includes = Transformer.sealSourceDirectory(d`.`);
}
