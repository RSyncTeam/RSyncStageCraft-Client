# Failed-test diagnostics for CI: the failed tests' names, messages and stack
# traces from the TRX files, redacted, in one short text file. The raw TRX
# files are never uploaded: they name the runner's machine, user and paths.
#
# Dot-source this file to use its functions. Redaction:
#   - each known path (workspace, temporary folders, profile, tool cache) is
#     replaced by its own token, so paths inside the repository stay readable;
#   - any other drive-letter or UNC path keeps only its last segment; a URL
#     such as http://127.0.0.1:5000/x is kept (its scheme is not a drive);
#   - each identifying name (machine, user, domain, runner) becomes <runner>.
# The summary fails closed: if any known path, any name, a drive-letter path
# or a UNC path survives anywhere in the text, it throws and writes nothing.

# A drive letter not glued to a letter, or glued to one but followed by a backslash (a URL scheme takes "://").
$script:DrivePath = '(?i)(?:(?<![A-Z])[A-Z]:[\\/]|(?<=[A-Z])[A-Z]:\\)[^\s"''<>|]*'
$script:UncPath = '\\\\[^\s\\/"''<>|]+[\\/][^\s"''<>|]*'
$script:MaxFailures = 50
$script:MaxField = 4000

function Get-SummaryTerms {
    # The runner's own paths and names, as this job sees them.
    param()
    $paths = [ordered]@{
        '<workspace>' = $env:GITHUB_WORKSPACE
        '<temp>' = $env:RUNNER_TEMP
        '<tools>' = $env:RUNNER_TOOL_CACHE
        '<user-temp>' = $env:TEMP
        '<user-tmp>' = $env:TMP
        '<profile>' = $env:USERPROFILE
        '<home>' = $env:HOME
    }
    $names = @(@($env:COMPUTERNAME, $env:USERNAME, $env:USERDOMAIN, $env:RUNNER_NAME) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    return @{ Paths = $paths; Names = $names }
}

function Get-CleanTerms {
    param([System.Collections.IDictionary]$Paths, [string[]]$Names)
    $cleanPaths = @()
    foreach ($key in $Paths.Keys) {
        $value = [string]$Paths[$key]
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        $value = $value.TrimEnd('\', '/')
        if ($value.Length -lt 3) { continue }
        $cleanPaths += [pscustomobject]@{ Token = $key; Path = $value }
    }
    # Longest first, so a path inside another is replaced whole.
    $cleanPaths = @($cleanPaths | Sort-Object { $_.Path.Length } -Descending)
    $cleanNames = @($Names | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique | Sort-Object Length -Descending)
    return @{ Paths = $cleanPaths; Names = $cleanNames }
}

function ConvertTo-RedactedText {
    param([string]$Text, [System.Collections.IDictionary]$Paths, [string[]]$Names)
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    $terms = Get-CleanTerms -Paths $Paths -Names $Names
    foreach ($p in $terms.Paths) {
        $Text = [regex]::Replace($Text, [regex]::Escape($p.Path), $p.Token, 'IgnoreCase')
    }
    $leaf = {
        param($m)
        $parts = $m.Value -split '[\\/]'
        $last = $parts[$parts.Length - 1]
        if ($last) { '<path>\' + $last } else { '<path>' }
    }
    $Text = [regex]::Replace($Text, $script:UncPath, $leaf)
    $Text = [regex]::Replace($Text, $script:DrivePath, $leaf)
    foreach ($n in $terms.Names) {
        $Text = [regex]::Replace($Text, [regex]::Escape($n), '<runner>', 'IgnoreCase')
    }
    if ($Text.Length -gt $script:MaxField) { $Text = $Text.Substring(0, $script:MaxField) + ' [cut]' }
    return $Text
}

function Assert-RedactedText {
    # Throws if any identifying text survived. The message never repeats it.
    param([string]$Text, [System.Collections.IDictionary]$Paths, [string[]]$Names)
    $terms = Get-CleanTerms -Paths $Paths -Names $Names
    foreach ($p in $terms.Paths) {
        if ($Text.IndexOf($p.Path, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw 'Redaction incomplete (a known path); no diagnostics written.' }
    }
    foreach ($n in $terms.Names) {
        if ($Text.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw 'Redaction incomplete (a name); no diagnostics written.' }
    }
    if ($Text -match $script:DrivePath) { throw 'Redaction incomplete (a drive path); no diagnostics written.' }
    if ($Text -match $script:UncPath) { throw 'Redaction incomplete (a network path); no diagnostics written.' }
}

function Get-NodeText {
    # An element's text whether PowerShell returns it as a string or as a node.
    param($Node)
    if ($null -eq $Node) { return '' }
    if ($Node -is [System.Xml.XmlNode]) { return $Node.InnerText }
    return [string]$Node
}

function Write-FailedTestSummary {
    # Writes the summary to OutputFile and returns the number of failed tests in it.
    param(
        [Parameter(Mandatory)][string]$ResultsDirectory,
        [Parameter(Mandatory)][string]$OutputFile,
        [Parameter(Mandatory)][string]$Configuration,
        [Parameter(Mandatory)][string]$Commit,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Paths,
        [Parameter(Mandatory)][AllowEmptyCollection()][AllowNull()][AllowEmptyString()][string[]]$Names
    )
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("configuration=$Configuration commit=$Commit")
    $count = 0
    $files = @()
    if (Test-Path -LiteralPath $ResultsDirectory) {
        $files = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter *.trx -Recurse -File | Sort-Object Name)
    }
    foreach ($f in $files) {
        # A file that does not parse is reported without its text, which would name the runner.
        try { [xml]$trx = Get-Content -LiteralPath $f.FullName -Raw }
        catch { throw 'A TRX file could not be read as XML; no diagnostics written.' }
        $c = $trx.TestRun.ResultSummary.Counters
        $lines.Add("summary total=$($c.total) passed=$($c.passed) failed=$($c.failed)")
        foreach ($r in @($trx.TestRun.Results.UnitTestResult)) {
            if ($null -eq $r -or $r.outcome -ne 'Failed') { continue }
            if ($count -ge $script:MaxFailures) { $lines.Add('more failed tests were left out'); break }
            $count++
            $lines.Add('---')
            $lines.Add('test: ' + (ConvertTo-RedactedText -Text (Get-NodeText $r.testName) -Paths $Paths -Names $Names))
            $lines.Add('message: ' + (ConvertTo-RedactedText -Text (Get-NodeText $r.Output.ErrorInfo.Message) -Paths $Paths -Names $Names))
            $lines.Add('stack: ' + (ConvertTo-RedactedText -Text (Get-NodeText $r.Output.ErrorInfo.StackTrace) -Paths $Paths -Names $Names))
        }
    }
    if ($files.Count -eq 0) { $lines.Add('no test results were found (the failure came before or outside the tests)') }
    elseif ($count -eq 0) { $lines.Add('no failed test results were found (the failure came outside the tests)') }
    $body = $lines -join "`n"
    # Fail closed: the whole text is checked before anything is written.
    Assert-RedactedText -Text $body -Paths $Paths -Names $Names
    $folder = Split-Path -Parent $OutputFile
    if ($folder) { New-Item -ItemType Directory -Force -Path $folder | Out-Null }
    Set-Content -LiteralPath $OutputFile -Value $body -Encoding utf8NoBOM
    return $count
}
