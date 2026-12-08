// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using BuildXL.Scheduler;
using Xunit;

namespace Test.BuildXL.Scheduler
{
    public class PipPerformanceDimensionsTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ProjectsOnlyUnambiguousAllowlistedValues(bool reverse)
        {
            string[] tags =
            {
                "component:one", "component:two", "component:one",
                "stage:compile:link", "stage:compile:link", "stage:",
                "empty: ", "invalid:new\nline", "internal:never-copy", "STAGE:inexact",
            };
            var keys = new HashSet<string>(StringComparer.Ordinal) { "component", "stage", "empty", "invalid" };
            var result = PipPerformanceDimensions.Collect(reverse ? tags.Reverse() : tags, keys);

            var dimension = Assert.Single(result.Where(pair => pair.Value != null));
            Assert.Equal("stage", dimension.Key);
            Assert.Equal("compile:link", dimension.Value);
        }
    }
}
