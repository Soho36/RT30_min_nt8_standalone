param(
    [string]$RoutedSource = 'I:\PycharmProjects\Accounts_staggering\nt8\RR_m_w_r_stoplimits_and_tplimit_InstanceID_WindowRR_Offsets_SafeExits_Routed_MaxRedRun.cs',
    [string]$GgSource = (Join-Path $PSScriptRoot 'GG_m_w_r_stoplimits_and_tplimit_InstanceID_WindowRR_Offsets_SafeExits_MaxGreenRun.cs'),
    [string]$SourceRoot = $PSScriptRoot,
    [string]$StaggeringNt8 = 'I:\PycharmProjects\Accounts_staggering\nt8',
    [string]$Python = 'I:\PycharmProjects\Accounts_staggering\venv\Scripts\python.exe'
)
# Compiles with the Roslyn build inside NinjaTrader 8 (C# 6+ like the strategies).
# Windows PowerShell's Add-Type is C# 5 and cannot parse the strategies' $"..." strings.
$ErrorActionPreference = 'Stop'
. (Join-Path $StaggeringNt8 'tests\NinjaTraderRoslyn.ps1')

$framework = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$basicReferences = @("$framework\mscorlib.dll", "$framework\System.dll", "$framework\System.Core.dll")
$workDir = Join-Path ([IO.Path]::GetTempPath()) ('StopTimeoutVerify-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workDir | Out-Null

# Compile C# source text to a DLL in $workDir, load it, and call <TypeName>.Run().
function Invoke-TestCode([string]$Code, [string]$Name, [string[]]$TypeNames) {
    $sourcePath = Join-Path $workDir "$Name.cs"
    [IO.File]::WriteAllText($sourcePath, $Code)
    $dllPath = Join-Path $workDir "$Name.dll"
    $result = Invoke-NinjaTraderRoslyn -Sources $sourcePath -References $basicReferences -OutputPath $dllPath
    if (-not $result.Success) {
        $result.Errors | Select-Object -First 15 | ForEach-Object { Write-Host $_ }
        throw "Test harness $Name failed to compile."
    }
    $assembly = [Reflection.Assembly]::LoadFrom($dllPath)
    foreach ($typeName in $TypeNames) {
        $method = $assembly.GetType($typeName, $true).GetMethod('Run')
        try { [void]$method.Invoke($null, @()) }
        catch [Reflection.TargetInvocationException] { throw $_.Exception.InnerException }
    }
}

$sources = @(
    (Join-Path $SourceRoot 'RR_m_w_r_stoplimits_and_tplimit_InstanceID_WindowRR_Offsets_SafeExits_MaxRedRun.cs'),
    $RoutedSource,
    $GgSource
)
$template = [IO.File]::ReadAllText((Join-Path $SourceRoot 'stop_timeout_tests.cs.txt'))
$routedTests = [IO.File]::ReadAllText((Join-Path $SourceRoot 'stop_timeout_routed_tests.cs.txt'))
$routedMembers = [regex]::Match($routedTests, '(?s)/\* ROUTED MEMBERS\r?\n(.*?)ROUTED MEMBERS \*/').Groups[1].Value
try {
    for ($index = 0; $index -lt $sources.Count; $index++) {
        $source = [IO.File]::ReadAllText($sources[$index])
        $fieldsStart = $source.IndexOf('        // Stop-limit escape')
        $fieldsEnd = $source.IndexOf("`n", $source.IndexOf('private string StopFallbackName', $fieldsStart))
        $entryFieldsStart = $source.IndexOf('        private Order entryTimeoutOrder;')
        $methodsStart = $source.IndexOf('        private void ResetEntryTimeoutTracking()')
        $methodsEnd = $source.IndexOf('        private bool ExceedsMax', $methodsStart)
        if ($entryFieldsStart -lt 0 -or $fieldsStart -lt 0 -or $fieldsEnd -lt 0 -or $methodsStart -lt 0 -or $methodsEnd -lt 0) {
            throw "Missing timeout implementation in $($sources[$index])"
        }
        $fields = $source.Substring($entryFieldsStart, $fieldsStart - $entryFieldsStart) + $source.Substring($fieldsStart, $fieldsEnd - $fieldsStart)
        $methods = $source.Substring($methodsStart, $methodsEnd - $methodsStart)
        $routed = $methods.Contains('AccountClosedOutsideStrategy(')
        # Members the strategy defines outside the extracted block.
        $extra = ''
        if (-not $methods.Contains('void Report(')) {
            $extra += "    private void Report(string message, LogLevel level) { Print(message); Log(message, level); }`n"
        }
        if ($routed) { $extra += $routedMembers }
        $code = $template.Replace('/* FIELDS */', $fields).Replace('/* METHODS */', $methods).Replace('/* EXTRA MEMBERS */', $extra)
        $types = @('TimeoutTests')
        if ($routed) {
            $code += "`n" + $routedTests
            $types += 'RoutedTimeoutTests'
        }
        Invoke-TestCode $code "TimeoutHarness$index" $types
        Write-Host "Timeout scenarios passed$(if ($routed) { ' (incl. routed account check)' }): $($sources[$index])"
    }

    # GG must equal RR through the RR->GG transform; gg_sync.py owns and self-tests it.
    & $Python (Join-Path $StaggeringNt8 'gg_sync.py') | Select-String 'Transform self-test' | ForEach-Object { Write-Host $_.Line }
    if ($LASTEXITCODE -ne 0) { throw 'gg_sync.py reported drift or a failed RR->GG self-test.' }

    $ggText = [IO.File]::ReadAllText($GgSource)
    $filterStart = $ggText.IndexOf('        private bool ExceedsMaxGreenRun()')
    $filterEnd = $ggText.IndexOf('        private bool IsTradeWindow(', $filterStart)
    if ($filterStart -lt 0 -or $filterEnd -lt 0) { throw 'Missing GG green-run filter.' }
    $greenTests = [IO.File]::ReadAllText((Join-Path $SourceRoot 'green_signal_tests.cs.txt'))
    $greenTests = $greenTests.Replace('/* GREEN FILTER */', $ggText.Substring($filterStart, $filterEnd - $filterStart))
    Invoke-TestCode $greenTests 'GreenSignal' @('GreenSignalTests')
}
finally {
    # Best effort: an antivirus scan can hold the DLLs briefly.
    Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
}

# Complete strategies + both routers against installed NT8 assemblies (API signatures).
$ntBin = 'C:\Program Files\NinjaTrader 8\bin'
$references = @(
    "$framework\mscorlib.dll", "$framework\System.dll", "$framework\System.Core.dll",
    "$framework\System.Xml.dll", "$framework\System.ComponentModel.DataAnnotations.dll",
    "$framework\WPF\WindowsBase.dll", "$framework\WPF\PresentationCore.dll",
    "$framework\WPF\PresentationFramework.dll", "$framework\System.Xaml.dll",
    "$ntBin\NinjaTrader.Core.dll", "$ntBin\NinjaTrader.Gui.dll",
    "$ntBin\Custom\Backup\NinjaTrader.Custom.dll",
    "$ntBin\SharpDX.dll", "$ntBin\SharpDX.Direct2D1.dll"
)
$result = Invoke-NinjaTraderRoslyn -Sources ($sources + (Join-Path $StaggeringNt8 'PropRouter.cs')) -References $references
if (-not $result.Success) {
    $result.Errors | Select-Object -First 15 | ForEach-Object { Write-Host $_ }
    throw 'Complete NT8 strategy compilation failed.'
}
Write-Host "All $($sources.Count) complete strategies compiled against installed NT8 assemblies."
