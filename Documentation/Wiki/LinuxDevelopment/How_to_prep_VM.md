# How to prepare a fresh Linux VM

## Install Prerequisites
### Ubuntu 22.04 and 24.04

On Ubuntu 22.04, enable the [Ubuntu .NET backports feed](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-decision#ubuntu-net-backports-package-repository) before installing the SDK:

```bash
sudo apt-get update
sudo apt-get install -y software-properties-common
sudo add-apt-repository --yes ppa:dotnet/backports
```

```bash
# install packages
# Note: libelf-dev, zlib1g-dev, and libnuma-dev are required by the eBPF sandbox (CODESYNC: Public/Src/Sandbox/Linux/ebpf/BuildXL.Sandbox.Linux.eBPF.dsc)
sudo apt-get update 
sudo apt-get install -y git build-essential libc6-dev openssh-server curl dotnet-sdk-10.0 clang libelf-dev zlib1g-dev libnuma-dev

# link libdl.so
sudo ln -vs /lib/x86_64-linux-gnu/libdl.so.2 /usr/lib/x86_64-linux-gnu/libdl.so
```

### Mariner / Azure Linux
```bash
sudo dnf install -y rsync glibc-static.x86_64 time dotnet-sdk-10.0 clang elfutils-libelf elfutils-libelf-devel zlib-devel libnuma-devel
```

## Install/configure git credentials provider

* follow https://github.com/GitCredentialManager/git-credential-manager#linux
* run `git config --global credential.credentialStore secretservice` (might require GUI)
* run `git config --global credential.helper cache && git config --global credential.helper 'cache --timeout=600000`

## Device code authentication
In order to do device code authentication in a Linux headless terminal, a security exception needs to be requested. Check this [link](https://eng.ms/docs/microsoft-security/ciso-organization/iamprotect/enterprise-iam/productivity-environment/tsgs/devicecodeflowdcfrestrictions) for details. Summarizing:
* Read the TSG linked above
* Watch the recommended training [video](https://microsoft.sharepoint.com/:v:/t/MicrosoftSecurityDayofLearningArchive/IQC2eIuoiE0rT7HzOObKnIjvATSBclBLrhVsuyypm9cAyBQ?e=lcPgIP)
* Request an exception [here](https://aka.ms/dcfexception) (this has to be renewed every 30 days)
* Connect to a Microsoft network (AzVPN, GSA, CorpNet, or Azure) before running any DCF-based sign-in.