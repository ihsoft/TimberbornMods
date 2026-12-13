#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dll = (Resolve-Path "$PSScriptRoot/bin/Debug/net10.0/CodeNav.dll").Path
$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$root = [IO.Directory]::CreateTempSubdirectory('CodeNav-').FullName
$server = [Diagnostics.Process]::new()
$script:id = 0

function Invoke-NavRpc([string] $Method, [hashtable] $Parameters, [switch] $Notify) {
    $request = @{ jsonrpc = '2.0'; method = $Method; params = $Parameters }
    if (!$Notify) { $request.id = ++$script:id }
    $server.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 10 -Compress))
    if ($Notify) { return }
    do {
        $line = $server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(90)).GetAwaiter().GetResult()
        if (!$line) { throw 'MCP closed stdout' }
        $reply = $line | ConvertFrom-Json -Depth 30
        if ($reply.error) { throw $line }
    } until ($reply.id -eq $request.id)
    return $reply.result
}

function Assert-NavQuery($Arguments, $ExpectedCount, $Refresh, $Text = '') {
    $reply = Invoke-NavRpc 'tools/call' @{ name = 'timberborn_code'; arguments = $Arguments }
    $value = $reply.content[0].text | ConvertFrom-Json
    if ($ExpectedCount -eq -1) {
        if ($reply.isError -and $value.state -eq 'error' -and $value.error.Contains($Text)) { return }
    } elseif ($value.state -eq 'current' -and $value.total -eq $ExpectedCount -and $value.refresh -eq $Refresh -and
              ($value.rows -join ' ').Contains($Text)) {
        return
    }
    throw "Unexpected reply for $($Arguments | ConvertTo-Json -Compress) $($reply.content[0].text)"
}

try {
    git init --quiet $root
    $data = Join-Path $root 'Dependencies/GameRoot/Timberborn_Data'
    foreach ($dir in @("$data/Managed", "$data/StreamingAssets", "$root/TimberDev", "$root/First", "$root/Second")) {
        [void][IO.Directory]::CreateDirectory($dir)
    }
    $version = "$data/StreamingAssets/Version.txt"
    Set-Content $version 'fixture'
    $managed = "$data/Managed/Fixture.dll"
    Set-Content $managed 'original'
    $shared = "$root/TimberDev/Linked.cs"
    Set-Content $shared 'public class Before {}'
    $project = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><Compile Include="../TimberDev/*.cs" /></ItemGroup>
</Project>
'@
    Set-Content "$root/First/First.csproj" $project
    Set-Content "$root/Second/Second.csproj" $project
    dotnet new sln -n AllMods --format sln -o $root
    dotnet sln "$root/AllMods.sln" add "$root/First/First.csproj" "$root/Second/Second.csproj"
    dotnet restore "$root/AllMods.sln" -p:NuGetAudit=false
    $server.StartInfo.FileName = 'dotnet'
    foreach ($arg in @($dll, '--root', $root, 'mcp')) {
        $server.StartInfo.ArgumentList.Add($arg)
    }
    $server.StartInfo.UseShellExecute = $false
    $server.StartInfo.CreateNoWindow = $true
    $server.StartInfo.RedirectStandardInput = $true
    $server.StartInfo.RedirectStandardOutput = $true
    $started = $server.Start()
    $init = Invoke-NavRpc 'initialize' @{
        protocolVersion = '2025-06-18'
        capabilities = @{}
        clientInfo = @{ name = 'test'; version = '1' }
    }
    if ($init.serverInfo.name -ne 'CodeNav') { throw 'Initialization failed' }
    Invoke-NavRpc 'notifications/initialized' @{} -Notify
    $tool = (Invoke-NavRpc 'tools/list' @{}).tools[0]
    if ($tool.name -ne 'timberborn_code' -or !$tool.inputSchema.properties.op) { throw 'Wrong tool schema' }
    Assert-NavQuery @{ op = 'def'; symbol = 'Before' } 2 reload
    $stamp = [IO.File]::GetLastWriteTimeUtc($shared)
    Set-Content $shared 'public class Edited {}'
    [IO.File]::SetLastWriteTimeUtc($shared, $stamp)
    Assert-NavQuery @{ op = 'def'; symbol = 'Edited' } 2 'updated 1'
    Assert-NavQuery @{ op = 'def'; symbol = 'Before' } -1 '' 'No symbol'
    Assert-NavQuery @{ op = 'def'; symbol = 'Edited'; project = 'Second' } 1 reuse 'Second'
    $extra = "$root/First/Extra.cs"
    Set-Content $extra 'class Extra : Edited {}'
    Assert-NavQuery @{ op = 'refs'; symbol = 'Edited' } 1 reload 'First/Extra.cs'
    Remove-Item -LiteralPath $extra
    Assert-NavQuery @{ op = 'refs'; symbol = 'Edited' } 0 reload
    Set-Content "$root/Second/Second.csproj" ($project.Replace('../TimberDev/*.cs', '../Other/*.cs'))
    Assert-NavQuery @{ op = 'def'; symbol = 'Edited' } 1 reload 'First'
    Set-Content $version 'fixture-next'
    Assert-NavQuery @{ op = 'status' } 2 reload
    $stamp = [IO.File]::GetLastWriteTimeUtc($managed)
    Set-Content $managed 'replaced'
    [IO.File]::SetLastWriteTimeUtc($managed, $stamp)
    Assert-NavQuery @{ op = 'status' } 2 reload
    Assert-NavQuery @{ op = 'status'; limit = 0 } -1 '' 'limit'
    Assert-NavQuery @{ op = 'def'; symbol = 'Edited'; project = 'First' } 1 reuse 'First'
    Set-Content $shared 'public class Edited : Missing {}'
    Assert-NavQuery @{ op = 'diagnostics' } 1 'updated 1' 'CS0246'
    Set-Content $shared 'public class Edited {}'
    Assert-NavQuery @{ op = 'diagnostics' } 0 'updated 1'
    Assert-NavQuery @{ op = 'diagnostics' } 0 reuse
    Write-Output 'CodeNav MCP and refresh checks passed.'
} finally {
    if ($started -and !$server.HasExited) {
        $server.StandardInput.Close()
        if (!$server.WaitForExit(5000)) { $server.Kill($true) }
    }
    $server.Dispose()
    $target = (Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($target) -eq $temp -and [IO.Path]::GetFileName($target) -like 'CodeNav-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
