<!-- SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com> -->
<!-- SPDX-License-Identifier: MIT -->

# Generated REAPI code

The `.cs` files here are generated from the `.proto` files in [`../protos/`](../protos/), those of the Remote Execution API
and `canonique/`, Tazel's own, by Grpc.Tools 2.86.0, with
`GrpcServices="Both"` (clients for Tazel, service bases for tests and Tazel's own server) and `Access="Internal"`.
Do not edit them. They are kept in the repository so that building Tazel needs no `protoc`, which Grpc.Tools does not
ship for every host Tazel builds on.

To regenerate them after updating the `.proto` files, build a throwaway project outside the repository:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Grpc.Tools" Version="2.86.0" PrivateAssets="all" />
    <PackageReference Include="Google.Protobuf" Version="3.36.2" />
    <PackageReference Include="Grpc.Net.Client" Version="2.85.0" />
    <Protobuf Include="<repository>/src/Canonique.Tazel.Reapi/protos/**/*.proto"
              ProtoRoot="<repository>/src/Canonique.Tazel.Reapi/protos"
              GrpcServices="Both" Access="Internal" OutputDir="$(MSBuildProjectDirectory)/out" CompileOutputs="true" />
  </ItemGroup>
</Project>
```

`dotnet build` writes the files to `out/` (the build itself may fail on the missing `*Grpc.cs` of message-only files;
the generated files are complete). Copy `out/` over this directory, then build and test Tazel.
