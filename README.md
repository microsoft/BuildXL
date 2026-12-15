# BuildXL (Microsoft Build Accelerator)

<img alt="BuildXL Icon" src="Public/Src/Branding/BuildXL.png" width=15%>

## Introduction

BuildXL (Microsoft Build Accelerator) is a build engine originally developed for large internal teams at Microsoft. Internally at Microsoft, BuildXL runs 150,000+ builds per day on [monorepo](https://en.wikipedia.org/wiki/Monorepo) codebases up to a half-terabyte in size with a half-million process executions per build. It leverages distribution to thousands of data center machines and petabytes of source code, package, and build output caching. Thousands of developers use BuildXL on their desktops for faster builds.

BuildXL accelerates multiple build languages, including:

* [JavaScript](Documentation/Wiki/Frontends/js-onboarding.md)
* [MSBuild](Documentation/Wiki/Frontends/MSBuild/Main.md)
* [Ninja (CMake)](Documentation/Wiki/Frontends/Ninja.md)
* Its own internal scripting language, DScript, an experimental TypeScript based format used as an intermediate language by a small number of teams inside Microsoft

BuildXL has a command-line interface. There are currently no plans to integrate it into Visual Studio. The project is open source in the spirit of transparency of our engineering system. You may find our technology useful if you face similar issues of scale. BuildXL integrates with MSBuild to schedule MSBuild project builds with BuildXL's caching and distribution; it does not replace MSBuild.

OS compatibility:
* Windows 10+
* Ubuntu 22.04, 24.04, 26.04
* Azure Linux 3
* WSL 3.0.5 (WSL2)

## Examples
See the `Examples/` folder for basic project examples. 

## Documentation
The BuildXL documentation landing page is [here](Documentation/INDEX.md) and look at [the developer guide](Documentation/Wiki/DeveloperGuide.md) in order to understand how to build and use BuildXL.

## Build Status - Azure DevOps Pipelines
[![Build status](https://dev.azure.com/mseng/Domino/_apis/build/status/15756?branchName=main)](https://dev.azure.com/mseng/Domino/_build/latest?definitionId=15756)
