#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$dll = (Resolve-Path "$PSScriptRoot/bin/Debug/net10.0/CodeNav.dll").Path
$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$root = [IO.Directory]::CreateTempSubdirectory('CodeNav-').FullName
$server = $null
$script:id = 0

function Start-NavClient([string] $Operation, [string] $Target = $root, [int] $Idle = 60) {
    $client = [Diagnostics.Process]::new()
    $client.StartInfo.FileName = 'dotnet'
    foreach ($arg in @($dll, '--root', $Target, $Operation)) {
        $client.StartInfo.ArgumentList.Add($arg)
    }
    $client.StartInfo.UseShellExecute = $false
    $client.StartInfo.CreateNoWindow = $true
    $client.StartInfo.RedirectStandardInput = $true
    $client.StartInfo.RedirectStandardOutput = $true
    $client.StartInfo.Environment['CODENAV_IDLE_SECONDS'] = "$Idle"
    [void]$client.Start()
    return $client
}

function Receive-NavResult($Client) {
    try {
        $output = $Client.StandardOutput.ReadToEndAsync()
        if (!$Client.WaitForExit(90000)) { throw 'CLI timed out' }
        $json = $output.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        if ($Client.ExitCode -ne 0) { throw "CLI failed $json" }
        return $json | ConvertFrom-Json
    } finally {
        $Client.Dispose()
    }
}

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
    if ($workerId -and $ExpectedCount -ge 0 -and $value.serverPid -ne $workerId) { throw 'MCP used another worker' }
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
    $server = Start-NavClient mcp
    $init = Invoke-NavRpc 'initialize' @{
        protocolVersion = '2025-06-18'
        capabilities = @{}
        clientInfo = @{ name = 'test'; version = '1' }
    }
    if ($init.serverInfo.name -ne 'CodeNav') { throw 'Initialization failed' }
    Invoke-NavRpc 'notifications/initialized' @{} -Notify
    $tool = (Invoke-NavRpc 'tools/list' @{}).tools[0]
    if ($tool.name -ne 'timberborn_code' -or !$tool.inputSchema.properties.op) { throw 'Wrong tool schema' }
    if ((Receive-NavResult (Start-NavClient server-info)).state -ne 'offline') { throw 'Unexpected eager startup' }
    $clients = 1..3 | ForEach-Object { Start-NavClient status }
    $results = $clients | ForEach-Object { Receive-NavResult $_ }
    $workerId = $results[0].serverPid
    if (!$workerId -or ($results.serverPid | Sort-Object -Unique).Count -ne 1 -or
        (($results.refresh | Sort-Object) -join ',') -ne 'reload,reuse,reuse') {
        throw "Cold clients did not share one load $($results | ConvertTo-Json -Depth 5)"
    }
    $other = Join-Path $root 'OtherCheckout'
    git init --quiet $other
    Copy-Item "$root/AllMods.sln" $other
    if ((Receive-NavResult (Start-NavClient server-info $other)).state -ne 'offline') { throw 'Root collision' }
    Assert-NavQuery @{ op = 'def'; symbol = 'Before' } 2 reuse
    $stamp = [IO.File]::GetLastWriteTimeUtc($shared)
    Set-Content $shared 'public class Edited {}'
    [IO.File]::SetLastWriteTimeUtc($shared, $stamp)
    Assert-NavQuery @{ op = 'def'; symbol = 'Edited' } 2 'updated 1'
    $batch = Start-NavClient batch
    $batch.StandardInput.WriteLine('{"op":"def","symbol":"Edited"}')
    $batch.StandardInput.Close()
    $answer = Receive-NavResult $batch
    if ($answer.serverPid -ne $workerId -or $answer.total -ne 2 -or $answer.refresh -ne 'reuse') {
        throw 'Batch missed the shared update'
    }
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
    $worker = Get-Process -Id $workerId
    $stop = Receive-NavResult (Start-NavClient server-stop)
    if ($stop.serverPid -ne $workerId -or !$worker.WaitForExit(10000)) { throw 'Shutdown failed' }
    $short = Receive-NavResult (Start-NavClient status $root 3)
    if ($short.refresh -ne 'reload') { throw 'Server did not restart' }
    $worker = Get-Process -Id $short.serverPid
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!$worker.WaitForExit(500) -and $timer.Elapsed.TotalSeconds -lt 8) {
        $info = Receive-NavResult (Start-NavClient server-info)
        if ($info.state -eq 'running' -and ($info.idleSeconds -ne 3 -or $info.workingSetBytes -le 0)) {
            throw 'Missing server diagnostics'
        }
    }
    if (!$worker.HasExited) { throw 'Idle shutdown failed during monitoring' }
    if ((Receive-NavResult (Start-NavClient server-info)).state -ne 'offline') { throw 'Server still online' }
    $workerId = $null
    Assert-NavQuery @{ op = 'status' } 2 reload
    Write-Output 'CodeNav CLI, batch, MCP, shared session, refresh and shutdown checks passed.'
} finally {
    if ($server -and !$server.HasExited) {
        $server.StandardInput.Close()
        if (!$server.WaitForExit(5000)) { $server.Kill($true) }
    }
    if ($server) { $server.Dispose() }
    if (Test-Path "$root/AllMods.sln") {
        $last = Receive-NavResult (Start-NavClient server-stop)
        if ($last.serverPid) {
            $remaining = Get-Process -Id $last.serverPid -ErrorAction SilentlyContinue
            if ($remaining) { [void]$remaining.WaitForExit(10000) }
        }
    }
    $target = (Resolve-Path -LiteralPath $root).Path
    if ([IO.Path]::GetDirectoryName($target) -eq $temp -and [IO.Path]::GetFileName($target) -like 'CodeNav-*') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
