param(
    [Parameter(Mandatory)][guid]$Ticket,
    [Parameter(Mandatory)][int]$OwnerPid,
    [Parameter(Mandatory)][string]$OwnerSid
)
$ErrorActionPreference = 'Stop'
$env:PSModulePath = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\Modules'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.User.Value -ne $OwnerSid) { throw 'Use the same Windows account that started CommShare.' }
$files = @(
# PUBLISH_FILE_HASHES
)
if (!$files.Count) { throw 'Use the published preparation script.' }
$base = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CommShare'
function Confirm-Directory([string]$path) {
    $directory = [IO.Directory]::CreateDirectory($path)
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid installation directory.' }
}
function Remove-StaleDirectories([string]$root, [string]$prefix, [string]$keepName) {
    foreach ($dir in @(Get-ChildItem -LiteralPath $root -Directory -Filter ($prefix + '*') -ErrorAction SilentlyContinue)) {
        if ($dir.Name -eq $keepName) { continue }
        try { Remove-Item -LiteralPath $dir.FullName -Recurse -Force -ErrorAction Stop } catch {}
    }
}
Confirm-Directory $base
$version = Join-Path $base 'engine-PUBLISH_BUILD_ID'
if (![IO.Directory]::Exists($version)) {
    $stage = Join-Path $base ([guid]::NewGuid().ToString('N'))
    Confirm-Directory $stage
    foreach ($entry in $files) {
        $target = Join-Path $stage $entry[0]
        [IO.File]::Copy((Join-Path $PSScriptRoot $entry[0]), $target)
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $entry[1]) { throw 'Package verification failed.' }
    }
    try { [IO.Directory]::Move($stage, $version) }
    catch [IO.IOException] { if (![IO.Directory]::Exists($version)) { throw } }
}
Confirm-Directory $version
Remove-StaleDirectories $base 'engine-' 'engine-PUBLISH_BUILD_ID'
$sessionRoot = Join-Path $base 'Sessions'
Confirm-Directory $sessionRoot
$userSession = Join-Path $sessionRoot $OwnerSid
Confirm-Directory $userSession
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true,$false)
foreach ($pair in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@($OwnerSid,'ReadAndExecute'))) {
    $sid = New-Object Security.Principal.SecurityIdentifier($pair[0])
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,$pair[1],'ContainerInherit,ObjectInherit','None','Allow')))
}
$acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
Set-Acl -LiteralPath $userSession -AclObject $acl
Set-Location -LiteralPath $version
# Start only packaged code with the system runtime and system PowerShell modules.
Get-ChildItem Env: | Where-Object { $_.Name -match '^(DOTNET_|CORECLR_|COR_|COMPLUS_)' } | ForEach-Object { [Environment]::SetEnvironmentVariable($_.Name,$null,'Process') }
$env:PSModulePath = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\Modules'
$env:DOTNET_EnableDiagnostics = '0'
$env:PATH = [Environment]::SystemDirectory
$runtime = Join-Path $version 'WindowsSharingRuntime.exe'
& $runtime --prepared $Ticket.ToString('N') $OwnerPid
exit $LASTEXITCODE
