# Focused checks of FailedTestSummary.ps1, run in CI before the build. They use
# synthetic TRX files that contain this runner's own paths and names (and
# synthetic ones), and never print any of them: each check prints only its
# label and PASS, or throws with its label.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'FailedTestSummary.ps1')

$checks = 0
function Pass([string]$Label) {
    $script:checks++
    Write-Host "redaction check $($script:checks): PASS $Label"
}
function Fail([string]$Label) { throw "redaction check failed: $Label" }

# The runner's own terms, with synthetic stand-ins for any that are unset, plus synthetic names.
$terms = Get-SummaryTerms
$synthetic = @{
    '<workspace>' = 'Q:\synthetic-work\Repo\Repo'
    '<temp>' = 'Q:\synthetic-work\_temp'
    '<tools>' = 'Q:\synthetic-tools'
    '<user-temp>' = 'Q:\Users\SYNTHU~1\AppData\Local\Temp'
    '<user-tmp>' = 'Q:\Users\SYNTHU~1\AppData\Local\Temp'
    '<profile>' = 'Q:\Users\synthuser'
    '<home>' = 'Q:\Users\synthuser'
}
$paths = [ordered]@{}
foreach ($key in $terms.Paths.Keys) {
    $value = $terms.Paths[$key]
    $paths[$key] = if ([string]::IsNullOrWhiteSpace($value)) { $synthetic[$key] } else { $value }
}
$names = @($terms.Names | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) + @('synthhost-0042', 'synthuser')
$pathValues = @($paths.Values | Where-Object { $_ })

$root = Join-Path ($env:RUNNER_TEMP ? $env:RUNNER_TEMP : [IO.Path]::GetTempPath()) ('rsc-redaction-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null

function Escape([string]$Text) { [System.Security.SecurityElement]::Escape($Text) }

function Write-Trx([string]$Path, [object[]]$Results) {
    $failed = @($Results | Where-Object { $_.Outcome -eq 'Failed' }).Count
    $body = foreach ($r in $Results) {
        $output = if ($r.Outcome -eq 'Failed') {
            "<Output><ErrorInfo><Message>$(Escape $r.Message)</Message><StackTrace>$(Escape $r.Stack)</StackTrace></ErrorInfo></Output>"
        } else { '' }
        "<UnitTestResult testName=""$(Escape $r.Name)"" outcome=""$($r.Outcome)"" computerName=""$(Escape $names[0])"">$output</UnitTestResult>"
    }
    $xml = @"
<?xml version="1.0" encoding="utf-8"?>
<TestRun id="00000000-0000-0000-0000-000000000000" name="synthetic" runUser="$(Escape $names[0])" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results>$($body -join '')</Results>
<ResultSummary outcome="Failed"><Counters total="$($Results.Count)" executed="$($Results.Count)" passed="$($Results.Count - $failed)" failed="$failed" /></ResultSummary>
</TestRun>
"@
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    Set-Content -LiteralPath $Path -Value $xml -Encoding utf8NoBOM
}

function Assert-Clean([string]$Text, [string]$Label) {
    # An independent check, broader than the script's own guard.
    foreach ($p in $pathValues) { if ($Text.IndexOf($p.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase) -ge 0) { Fail "$Label (a known path survived)" } }
    foreach ($n in $names) { if ($Text.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { Fail "$Label (a name survived)" } }
    if ($Text -match '(?<![A-Za-z])[A-Za-z]:[\\/]' -or $Text -match '[A-Za-z]:\\') { Fail "$Label (a drive path survived)" }
    if ($Text -match '\\\\[^\\\s]+\\') { Fail "$Label (a network path survived)" }
}

try {
    # 1. Every kind of identifying text, in names, messages and stack traces, is redacted; useful text is kept.
    $everything = @()
    foreach ($p in $pathValues) {
        $everything += "$p\tests\Sample.cs:line 12"
        $everything += ($p.ToUpperInvariant() + '/lower/Case.cs')
    }
    foreach ($n in $names) { $everything += "host $n, $($n.ToUpperInvariant()), x$($n.ToLowerInvariant())x" }
    $everything += 'P:\elsewhere\folder\Leaf.dll'
    $everything += 'file:///P:/elsewhere/uri/Leaf2.txt'
    $everything += '\\synthserver\share\folder\Leaf3.log'
    $everything += 'gluedP:\elsewhere\Leaf4.cs'
    $everything += 'http://127.0.0.1:5000/kept/url'
    $everything += 'Q:\Users\SYNTHU~1\AppData\Local\Temp\rsc-r6-storage\abc\file'
    $mixed = $everything -join ' ; '
    $long = 'Assert.Equal() Failure: ' + ('x' * 5000) + " $($names[0])"
    $results = @(
        [pscustomobject]@{ Name = "Sample.Test.One($($names[-1]))"; Outcome = 'Failed'; Message = "Assert.True() Failure & <expected> $mixed"; Stack = "   at Sample.Test.One() in $($paths['<workspace>'])\tests\Sample.cs:line 42" },
        [pscustomobject]@{ Name = 'Sample.Test.Long'; Outcome = 'Failed'; Message = $long; Stack = $mixed },
        [pscustomobject]@{ Name = 'Sample.Test.Passed'; Outcome = 'Passed' }
    )
    Write-Trx (Join-Path $root 'one\results\a.trx') $results
    $out = Join-Path $root 'one\out\failed.txt'
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'one\results') -OutputFile $out -Configuration Release -Commit '0000000' -Paths $paths -Names $names
    if ($count -ne 2) { Fail 'two failed tests are summarised' }
    $text = Get-Content -LiteralPath $out -Raw
    Assert-Clean $text 'no identifying text in the summary'
    Pass 'no identifying text in the summary'
    if ($text -notmatch 'test: Sample\.Test\.One\(<runner>\)') { Fail 'the failed test name is kept, its name part redacted' }
    if ($text -notmatch 'test: Sample\.Test\.Long') { Fail 'the second failed test is listed' }
    if ($text -match 'Sample\.Test\.Passed') { Fail 'a passed test is not listed' }
    Pass 'only failed tests are listed, by name'
    if ($text -notmatch [regex]::Escape('<workspace>\tests\Sample.cs:line 42')) { Fail 'a repository path keeps its relative part and line' }
    if ($text -notmatch [regex]::Escape('<path>\Leaf.dll') -or $text -notmatch [regex]::Escape('<path>\Leaf3.log') -or $text -notmatch [regex]::Escape('<path>\Leaf2.txt')) { Fail 'other paths keep only their last segment' }
    if ($text -notmatch [regex]::Escape('glued<path>\Leaf4.cs')) { Fail 'a drive path glued to a word is redacted' }
    if ($text -notmatch [regex]::Escape('http://127.0.0.1:5000/kept/url')) { Fail 'a URL is kept' }
    if ($text -notmatch [regex]::Escape('Failure & <expected>')) { Fail 'the message text is kept, decoded' }
    Pass 'useful text is kept'
    if ($text -notmatch [regex]::Escape(' [cut]')) { Fail 'a long field is cut' }
    if ($text -notmatch 'summary total=3 passed=1 failed=2') { Fail 'the counters are kept' }
    Pass 'long fields are cut, counters kept'

    # 2. No results at all (a failure before the tests): one line, nothing identifying.
    $out2 = Join-Path $root 'two\failed.txt'
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'absent') -OutputFile $out2 -Configuration Debug -Commit '0000000' -Paths $paths -Names $names
    $text = Get-Content -LiteralPath $out2 -Raw
    if ($count -ne 0 -or $text -notmatch 'no test results were found') { Fail 'no results are reported as such' }
    Pass 'no results are reported as such'

    # 3. Results with no failure, and a file with a single result.
    Write-Trx (Join-Path $root 'three\a.trx') @([pscustomobject]@{ Name = 'Sample.Only'; Outcome = 'Passed' })
    $out3 = Join-Path $root 'three-out\failed.txt'
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'three') -OutputFile $out3 -Configuration Debug -Commit '0000000' -Paths $paths -Names $names
    if ($count -ne 0 -or (Get-Content -LiteralPath $out3 -Raw) -notmatch 'no failed test results were found') { Fail 'results without a failure are reported as such' }
    Write-Trx (Join-Path $root 'four\a.trx') @([pscustomobject]@{ Name = 'Sample.Single'; Outcome = 'Failed'; Message = "single $($names[0])"; Stack = '' })
    $out4 = Join-Path $root 'four-out\failed.txt'
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'four') -OutputFile $out4 -Configuration Debug -Commit '0000000' -Paths $paths -Names $names
    $text = Get-Content -LiteralPath $out4 -Raw
    if ($count -ne 1 -or $text -notmatch 'message: single <runner>') { Fail 'a single failed result is read and redacted' }
    Pass 'results without failures, and a single result'

    # 4. At most 50 failed tests.
    $many = foreach ($i in 1..60) { [pscustomobject]@{ Name = "Sample.Many$i"; Outcome = 'Failed'; Message = 'm'; Stack = '' } }
    Write-Trx (Join-Path $root 'five\a.trx') $many
    $out5 = Join-Path $root 'five-out\failed.txt'
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'five') -OutputFile $out5 -Configuration Debug -Commit '0000000' -Paths $paths -Names $names
    if ($count -ne 50 -or (Get-Content -LiteralPath $out5 -Raw) -notmatch 'more failed tests were left out') { Fail 'at most 50 failed tests' }
    Pass 'at most 50 failed tests'

    # 5. The guard throws on each kind of surviving text, and passes clean text.
    $cases = @(
        @{ Label = 'a name'; Text = "left $($names[-1]) right" },
        @{ Label = 'a known path'; Text = "left $($pathValues[0]) right" },
        @{ Label = 'a drive path'; Text = 'left P:\x right' },
        @{ Label = 'a forward-slash drive path'; Text = 'left P:/x right' },
        @{ Label = 'a network path'; Text = 'left \\synthserver\share right' },
        @{ Label = 'a drive path glued to a word'; Text = 'leftP:\x right' }
    )
    foreach ($case in $cases) {
        $threw = $false
        try { Assert-RedactedText -Text $case.Text -Paths $paths -Names $names } catch { $threw = $true }
        if (-not $threw) { Fail "the guard refuses $($case.Label)" }
    }
    Assert-RedactedText -Text 'clean <workspace>\tests\Sample.cs <path>\Leaf.dll <runner>' -Paths $paths -Names $names
    Pass 'the guard refuses each kind of surviving text and passes clean text'

    # 6. Unset names (null or empty) are accepted, and a TRX file that is not XML is refused without its text.
    $count = Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'four') -OutputFile (Join-Path $root 'six-a\failed.txt') -Configuration Debug -Commit '0000000' -Paths $paths -Names (@($names) + @($null, ''))
    if ($count -ne 1) { Fail 'unset names are accepted' }
    New-Item -ItemType Directory -Force -Path (Join-Path $root 'bad') | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'bad\a.trx') -Value ("<TestRun runUser=""$($names[-1])"">") -Encoding utf8NoBOM
    $message = $null
    try { Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'bad') -OutputFile (Join-Path $root 'bad-out\failed.txt') -Configuration Debug -Commit '0000000' -Paths $paths -Names $names | Out-Null }
    catch { $message = $_.Exception.Message }
    if ($null -eq $message -or $message.IndexOf($names[-1], [StringComparison]::OrdinalIgnoreCase) -ge 0 -or (Test-Path -LiteralPath (Join-Path $root 'bad-out\failed.txt'))) { Fail 'an unreadable TRX file is refused without its text' }
    Pass 'unset names, and an unreadable TRX file'

    # 7. Fail closed end to end: identifying text the redaction does not reach (here, in the header) means no file at all.
    $out6 = Join-Path $root 'six\failed.txt'
    $threw = $false
    try {
        Write-FailedTestSummary -ResultsDirectory (Join-Path $root 'one\results') -OutputFile $out6 -Configuration "Release-$($names[-1])" -Commit '0000000' -Paths $paths -Names $names | Out-Null
    } catch { $threw = $true }
    if (-not $threw -or (Test-Path -LiteralPath $out6)) { Fail 'an incomplete redaction writes nothing' }
    Pass 'an incomplete redaction writes nothing'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "redaction checks: $checks passed"
