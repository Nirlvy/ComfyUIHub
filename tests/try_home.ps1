# Single manual action on an isolated debug window or its temporary browser.
param(
  [ValidateSet("home-review","home-resume","install-test","install-review")][string] $Mode = "home-review",
  [ValidateSet("window","browser")][string] $Surface = "window",
  [Parameter(Mandatory)][string] $Step
)
$ErrorActionPreference = "Stop"
if ($Mode -like 'install-*' -and $Surface -ne "window") { throw "Use the WPF window for installation" }
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$root = (Resolve-Path -LiteralPath "build/checks/$Mode").Path
$out = Join-Path $root "$Surface.out"
$log = Join-Path $root "$Surface.log"
$pidFile = Join-Path $root "$Surface.pid"
$previous = if (Test-Path -LiteralPath $out) { Get-Content $out -TotalCount 1 -Encoding utf8 }
if ($Step -eq "boot") {
    if ((Test-Path $pidFile) -and (Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue)) {
        throw "Use screen to revisit the existing test session"
    }
    if ($Surface -eq "window") {
        $exe = (Resolve-Path build/bin/Debug/net10.0-windows/win-x64/ComfyUI.Hub.exe).Path
        $arguments = @("--smoke-features",$Mode)
    } else {
        $exe = (Get-Command node.exe).Source
        $arguments = @("tests/browser_home.cjs",$Mode)
    }
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $PWD -WindowStyle Hidden -PassThru -RedirectStandardError $log
    $process.Id | Set-Content $pidFile
} else {
    $process = Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue
    $inputPath = Join-Path $root "$Surface.in"
    [IO.File]::WriteAllText($inputPath + ".tmp", $Step)
    [IO.File]::Move($inputPath + ".tmp", $inputPath)
    if ($Step -eq "exit") { if ($process) { $process.WaitForExit(20000) }; return }
}
for ($i=0; $i -lt 900; $i++) {
    Start-Sleep -Milliseconds 160
    if (Test-Path $out) {
        $lines = @(Get-Content $out -Encoding utf8)
        if ($lines[0] -ne $previous) {
            Write-Output "build/screenshots/$($lines[0]).png"
            $lines | Select-Object -Skip 1
            return
        }
    }
    if ($process.HasExited) { Get-Content $log -Tail 8; throw "Session ended" }
}
throw "No response to $Step"
