[CmdletBinding()]
param(
    [string]$UnityPath,
    [string]$OutputPath
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "examples/UnityProject"
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "templates/unity/Y4NGZInteractions.AuthoringTools.unitypackage"
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
New-Item -ItemType Directory -Path (Split-Path -Parent $OutputPath) -Force | Out-Null

if ([string]::IsNullOrWhiteSpace($UnityPath)) {
    $candidates = @(
        "C:\Program Files\Unity\Hub\Editor\2022.3.62f2\Editor\Unity.exe",
        "C:\Program Files\Unity\Hub\Editor\2022.3.62f1\Editor\Unity.exe",
        "C:\Program Files\Unity\Hub\Editor\2022.3.9f1\Editor\Unity.exe"
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $UnityPath = $candidate
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($UnityPath) -or -not (Test-Path -LiteralPath $UnityPath -PathType Leaf)) {
    throw "Unity Editor executable not found. Pass -UnityPath <path-to-Unity.exe>."
}

$logPath = Join-Path $env:TEMP "y4ngz-interactions-export-unitypackage.log"
$arguments = @(
    "-batchmode",
    "-nographics",
    "-quit",
    "-projectPath", $projectPath,
    "-exportPackage", "Assets/Editor", $OutputPath,
    "-logFile", $logPath
)

$process = Start-Process -FilePath $UnityPath -ArgumentList $arguments -Wait -PassThru -NoNewWindow
if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $OutputPath -PathType Leaf)) {
    throw "Unity exportPackage failed (exit $($process.ExitCode)). Inspect log: $logPath"
}

Write-Output "Exported Unity authoring tools package: $OutputPath"
