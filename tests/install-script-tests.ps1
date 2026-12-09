param([Parameter(Mandatory = $true)][string]$InstallerPath)
$ErrorActionPreference = 'Stop'
function Assert($condition, [string]$message) { if (-not $condition) { throw $message } }
$root = Join-Path ([IO.Path]::GetTempPath()) ('gorynych-installer-test-' + [Guid]::NewGuid().ToString('N'))
[string]$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
[void][IO.Directory]::CreateDirectory($root)
$saved = @{}
foreach ($key in @('TEMP', 'TMP', 'LOCALAPPDATA', 'GORYNYCH_INSTALL_ARGS', 'GORYNYCH_TEST_LOG', 'GORYNYCH_TEST_SETUP_CODE', 'GORYNYCH_TEST_UPDATE_CODE')) {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}
try {
    $env:TEMP = $root; $env:TMP = $root
    $env:LOCALAPPDATA = Join-Path $root 'local'
    $env:GORYNYCH_TEST_LOG = Join-Path $root 'calls.txt'
    $env:GORYNYCH_TEST_SETUP_CODE = '0'
    $env:GORYNYCH_TEST_UPDATE_CODE = '0'
    $env:GORYNYCH_INSTALL_ARGS = '--no-task'
    $package = Join-Path $root 'Gorynych'
    [void][IO.Directory]::CreateDirectory($package)
    $source = Join-Path $root 'fake.cs'
    [IO.File]::WriteAllText($source, @'
using System;
using System.IO;
class FakeService {
    static int Main(string[] args) {
        File.AppendAllText(Environment.GetEnvironmentVariable("GORYNYCH_TEST_LOG"), string.Join("|", args) + "\n");
        int code;
        return int.TryParse(Environment.GetEnvironmentVariable(args[0] == "update" ? "GORYNYCH_TEST_UPDATE_CODE" : "GORYNYCH_TEST_SETUP_CODE"), out code) ? code : 0;
    }
}
'@)
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
    & $csc /nologo /target:exe "/out:$package\Gorynych.Service.exe" $source
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the fake service.' }
    $script:fixtureArchive = Join-Path $root 'gorynych-windows-x64.zip'
    $script:fixtureSums = Join-Path $root 'SHA256SUMS'
    Compress-Archive -Path $package -DestinationPath $script:fixtureArchive
    $hash = (Get-FileHash -LiteralPath $script:fixtureArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($script:fixtureSums, "$hash  gorynych-windows-x64.zip`n")
    function Invoke-WebRequest {
        param([string]$Uri, [string]$OutFile, [switch]$UseBasicParsing)
        if ($Uri.EndsWith('/gorynych-windows-x64.zip')) { Copy-Item -LiteralPath $script:fixtureArchive -Destination $OutFile }
        elseif ($Uri.EndsWith('/SHA256SUMS')) {
            # Simulates a nightly republished mid-download: the first read is stale.
            if ($script:staleSumsReads -gt 0) { $script:staleSumsReads--; [IO.File]::WriteAllText($OutFile, (('0' * 64) + '  gorynych-windows-x64.zip' + "`n")) }
            else { Copy-Item -LiteralPath $script:fixtureSums -Destination $OutFile }
        }
        else { throw "Unexpected URL: $Uri" }
    }
    $text = [IO.File]::ReadAllText($InstallerPath)
    $installer = [scriptblock]::Create($text) # syntax check, including Windows PowerShell 5.1
    & $installer '--yes' '--agents' 'codex-acp'
    Assert ($global:LASTEXITCODE -eq 0) 'Fresh installation failed.'
    $service = Join-Path $env:LOCALAPPDATA 'Programs\Gorynych\Gorynych.Service.exe'
    Assert (Test-Path -LiteralPath $service) 'Archive layout did not install the service.'
    $calls = @(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG)
    Assert ($calls.Count -eq 1 -and $calls[0] -eq 'setup|--yes|--agents|codex-acp') 'Direct setup arguments were not preserved.'

    $env:GORYNYCH_INSTALL_ARGS = '--no-zed --agents "claude-acp,codex-acp"'
    $env:GORYNYCH_TEST_SETUP_CODE = '7'
    Invoke-Expression $text
    Assert ($global:LASTEXITCODE -eq 7) 'Setup exit code was not propagated through iex.'
    Assert ($ErrorActionPreference -eq 'Stop') 'The installer changed the caller error preference.'
    $calls = @(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG)
    Assert ($calls.Count -eq 3 -and $calls[1].StartsWith('update|') -and $calls[2] -eq 'setup|--no-zed|--agents|claude-acp,codex-acp') ("Update or environment arguments were incorrect: " + ($calls -join ', '))

    $env:GORYNYCH_TEST_UPDATE_CODE = '5'
    & $installer
    Assert ($global:LASTEXITCODE -eq 1) 'Failed update did not stop the installer.'
    $calls = @(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG)
    Assert ($calls.Count -eq 4 -and $calls[3].StartsWith('update|')) 'Setup ran after a failed update.'

    $env:GORYNYCH_TEST_UPDATE_CODE = '0'
    $env:GORYNYCH_TEST_SETUP_CODE = '0'
    $script:staleSumsReads = 1
    & $installer
    Assert ($global:LASTEXITCODE -eq 0) 'A nightly republished during the download was not accepted on its new SHA256SUMS.'
    Assert ($script:staleSumsReads -eq 0) 'The stale SHA256SUMS was not read.'
    $calls = @(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG)
    Assert ($calls.Count -eq 6 -and $calls[4].StartsWith('update|') -and $calls[5].StartsWith('setup|')) ("Republished nightly did not install: " + ($calls -join ', '))

    [IO.File]::WriteAllText($script:fixtureSums, (('0' * 64) + '  gorynych-windows-x64.zip' + "`n"))
    $env:LOCALAPPDATA = Join-Path $root 'bad-checksum'
    & $installer
    Assert ($global:LASTEXITCODE -eq 1) 'A bad checksum was accepted.'
    Assert (-not (Test-Path -LiteralPath $env:LOCALAPPDATA)) 'A bad checksum wrote an installation.'
    Assert (@(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG).Count -eq 6) 'A bad checksum started the service.'
    Assert (@(Get-ChildItem -LiteralPath $root -Directory -Filter 'gorynych-install-*').Count -eq 0) 'Installer temporary files were not cleaned up.'
    $env:GORYNYCH_INSTALL_ARGS = '--yes; throw "must not run"'
    & $installer
    Assert ($global:LASTEXITCODE -eq 1) 'PowerShell expressions were accepted in environment arguments.'
    Assert (@(Get-Content -LiteralPath $env:GORYNYCH_TEST_LOG).Count -eq 6) 'Invalid environment arguments started the service.'
    Write-Host 'Installer checks passed.'
    $global:LASTEXITCODE = 0
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key], 'Process') }
    if ([IO.Path]::GetFullPath($root).StartsWith($tempRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($root) -match '^gorynych-installer-test-[a-f0-9]{32}$' -and (Test-Path -LiteralPath $root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
