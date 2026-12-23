// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Tests the package as a user gets it: packs the library, and builds and runs a project outside of the repository with it.
//
//   dotnet run eng/PackageTest.cs

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;

var root = Path.Combine(Path.GetTempPath(), "XenoAtom.Qmp test " + Guid.NewGuid().ToString("N")[..8]); // With spaces
try
{
    var packages = Path.Combine(root, "packages");
    var project = Path.Combine(root, "My Program");
    Directory.CreateDirectory(project);
    Run(Path.GetFullPath(Path.Combine(GetFolder(), "..")), "pack", Path.Combine("src", "XenoAtom.Qmp"), "-c", "Release", "-o", packages, "--artifacts-path", Path.Combine(root, "artifacts"), "-p:MinVerVersionOverride=0.0.1-test");

    using (var package = ZipFile.OpenRead(Directory.GetFiles(packages, "*.nupkg").Single()))
    {
        foreach (var file in (string[])["lib/net11.0/XenoAtom.Qmp.dll", "lib/net11.0/XenoAtom.Qmp.xml", "readme.md", "XenoAtom.Qmp.png"]) Check(package.GetEntry(file) is not null, $"the package contains {file}");
        using var reader = new StreamReader(package.GetEntry("XenoAtom.Qmp.nuspec")!.Open());
        Check(!reader.ReadToEnd().Contains("<dependency ", StringComparison.Ordinal), "the package has no dependency");
    }

    File.WriteAllText(Path.Combine(root, "nuget.config"), """
        <configuration>
          <packageSources>
            <clear />
            <add key="test" value="packages" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
        </configuration>
        """);
    File.WriteAllText(Path.Combine(project, "My Program.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <OutputType>Exe</OutputType>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <IsAotCompatible>true</IsAotCompatible>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="XenoAtom.Qmp" Version="0.0.1-test" />
          </ItemGroup>
        </Project>
        """);
    File.WriteAllText(Path.Combine(project, "Program.cs"), """"
        using System.Net;
        using System.Net.Sockets;
        using System.Text.Json.Nodes;
        using XenoAtom.Qmp;

        // Something that answers like QEMU, which is not on every computer.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(peer.GetStream());
            using var writer = new StreamWriter(peer.GetStream()) { AutoFlush = true };
            await writer.WriteLineAsync("""{"QMP": {"version": {"qemu": {"micro": 0, "minor": 2, "major": 11}, "package": ""}, "capabilities": []}}""");
            while (await reader.ReadLineAsync() is { } line)
            {
                var command = JsonNode.Parse(line)!;
                var result = (string?)command["execute"] == "query-status" ? """{"running": true, "status": "running"}""" : "{}";
                await writer.WriteLineAsync($$"""{"id": "{{command["id"]}}", "return": {{result}}}""");
            }
        });

        await using (var client = await QmpClient.ConnectAsync(listener.LocalEndpoint))
        {
            Console.WriteLine($"QEMU {client.Greeting.Version} is {(await client.QueryStatusAsync()).Status}");
        }
        await server;
        """");
    Check(Run(project, "run", "-c", "Release").Contains("QEMU 11.2.0 is running", StringComparison.Ordinal), "a program with the package controls a virtual machine");
    Console.WriteLine("Passed");
    return 0;
}
catch (InvalidOperationException exception)
{
    Console.WriteLine($"FAILED: {exception.Message}");
    return 1;
}
finally
{
    try
    {
        Directory.Delete(root, recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Cannot delete {root}: {exception.Message}"); // The compiler server can still have a file open
    }
}

static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static void Check(bool condition, string text) => Console.WriteLine(condition ? $"ok: {text}" : throw new InvalidOperationException(text));

string Run(string folder, params string[] arguments)
{
    var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
    start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
    start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
    // "dotnet run" sets some of these for its own SDK
    foreach (var name in start.Environment.Keys.Where(static name => name.StartsWith("MSBuild", StringComparison.Ordinal) || name is "DOTNET_HOST_PATH").ToArray()) start.Environment.Remove(name);
    // The version is always the same, so the package must not go into the cache of the user.
    if (folder.StartsWith(root, StringComparison.Ordinal)) start.Environment["NUGET_PACKAGES"] = Path.Combine(root, "cache");
    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd() + error.Result;
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"dotnet {string.Join(' ', arguments)} ended with {process.ExitCode}\n{output}");
}
