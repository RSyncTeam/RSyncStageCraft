# Failed-test diagnostics for CI: the failed tests' names, messages and stack
# traces from the TRX files, redacted, in one short text file. The raw TRX
# files are never uploaded: they name the runner's machine, user and paths.
#
# Dot-source this file to use its functions. Redaction:
#   - each known path (workspace, temporary folders, profile, tool cache) is
#     replaced by its own token; a workspace path keeps its relative part when
#     that is plain (segments of letters, digits, dot, dash and underscore that
#     do not start with a dot, then ":line N"), written with forward slashes,
#     as in <workspace>/tests/File.cs:line 42; any other known path is
#     replaced with whatever path follows it, keeping only a file name;
#   - a URL is kept only when it is http, https, ws, wss or ftp, starts a
#     word, and holds no backslash, no encoded slash, colon or pipe, and,
#     after its host, no colon and no two slashes (so no drive at all);
#   - everything else that looks like a path is replaced to the end of its
#     line (paths may hold spaces and apostrophes). A path starts at: a drive
#     (any letter, colon and slash or backslash, wherever it stands); any two
#     slashes or backslashes together (\\server, \\?\, //server, \/, s3://);
#     the word before any backslash (so C:dir\x and dir\x count too); a
#     drive-relative path with either slash (C:dir/x); or a slash, a segment
#     and a slash (/c/Users/x, ~/d/x; at a word start the first segment may
#     hold spaces); or any word holding a percent-encoded backslash or slash. Only
#     a last segment naming a file with a listed extension is kept, as in
#     <path>/File.cs:line 42; a directory is never kept. Backslashes in other
#     text (escapes, patterns) are treated the same way: lost, never leaked;
#   - each identifying name (machine, user, domain, runner) becomes <runner>.
# The output never holds a backslash. The summary fails closed: if any known
# path, any name, any backslash, or (outside a kept URL) a drive or two
# slashes together, an encoded slash or a slash path survives, it throws and writes nothing.

# A kept URL: a listed scheme at the start of a word; group 1 is the rest, which must hold no drive.
# Atomic, and refused when a backslash follows, so a URL never keeps a word that a path continues.
$script:KeptUrl = '(?i)(?<![A-Za-z0-9_])(?:https?|wss?|ftp)://((?>[^\s"<>|\\\x01]*))(?!\\)'
# The plain relative part kept after <workspace>.
# Each segment starts with a letter, digit or underscore, so "." and ".." never climb out of the workspace.
$script:WorkspaceRest = '((?:[\\/][A-Za-z0-9_][A-Za-z0-9_.\-]*)*(?::line \d+)?)'
# Where a path starts (see above).
# A fourth start: a slash, a segment and another slash (/c/Users/x, -I/opt/x, ~/d/x, <P>/x/y); at the
# start of a word, or after ">" or a name, the first segment may hold spaces (/Program Files/x).
$script:SlashStart = '(?:/[^/\s"<>|\x01]+/|(?<![^\s"''(\[{=:,;>\x01\x02])/[^/\s"<>|\x01][^/"<>|\x01\r\n\t]*/)'
# The drive start also covers a drive-relative path (C:dir/x or C:dir\x). The backslash start begins only
# at the start of a run, and the drive start stops at the next colon, so a long run is scanned once,
# not once per character.
# A fifth start: the start of any word that holds a percent-encoded backslash or slash, once or more
# encoded (C:%5Cx, D%3A%5Cx, %2Fhome%2Fx, dir%5Cx, %255C). The guard refuses any such separator.
$script:EncodedSeparator = '%(?:25)*(?:5C|2F)'
$script:EncodedBody = '(?<![^\s"''<>|\x01\\/])[^\s"''<>|\x01\\/]*?' + $script:EncodedSeparator
$script:EncodedStart = '(?i)' + $script:EncodedSeparator
$script:PathStart = '(?i)(?:[A-Z]:[^\s\\/"''<>|\x01:]*[\\/]|[\\/]{2}|' + $script:EncodedBody + '|(?<![^\s"''<>|\x01\\/])[^\s"''<>|\x01\\/]*\\|' + $script:SlashStart + ')'
# Every pattern runs with a time limit; running out throws, so the summary fails closed.
$script:RegexTimeout = [TimeSpan]::FromSeconds(10)
# A path runs to the end of its line, a tab, a double quote, an angle bracket, a pipe or a kept URL.
$script:PathBody = '[^\r\n\t"<>|\x01]*'
$script:AnyPath = $script:PathStart + $script:PathBody
# The last segment kept after <path>: a file with one of these extensions, then anything to the end of the line.
$script:KeptLeaf = '(?i)^[^\\/]*\.(?:cs|dll|exe|pdb|json|xml|txt|log|trx|blob|zip|ps1|yml)(?![A-Za-z0-9_-])'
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

function Edit-Text {
    # [regex]::Replace with the time limit; Replacement is a string or a script block.
    param([string]$InputText, [string]$Pattern, $Replacement, [switch]$IgnoreCase)
    $options = if ($IgnoreCase) { [System.Text.RegularExpressions.RegexOptions]::IgnoreCase } else { [System.Text.RegularExpressions.RegexOptions]::None }
    $rx = [regex]::new($Pattern, $options, $script:RegexTimeout)
    if ($Replacement -is [scriptblock]) { return $rx.Replace($InputText, [System.Text.RegularExpressions.MatchEvaluator]$Replacement) }
    return $rx.Replace($InputText, [string]$Replacement)
}

function Test-Text {
    param([string]$InputText, [string]$Pattern)
    return [regex]::new($Pattern, [System.Text.RegularExpressions.RegexOptions]::None, $script:RegexTimeout).IsMatch($InputText)
}

function Test-KeptUrl($Match) {
    # A listed URL whose rest holds no colon and no two slashes after its host (so no drive, glued or
    # not, and no network path in its path or query), no colon in its host except before a port's
    # digits, no drive letter, colon and slash or backslash or end anywhere, and no percent-encoded
    # backslash, slash, colon or pipe (C%7C/x), once or more encoded.
    return -not (Test-Text $Match.Groups[1].Value '(?i)^[^/?#]*[/?#].*(?::|//)|^[^/?#:]*:(?!\d*(?:[/?#]|$))|[A-Z]:(?:[\\/]|$)|%(?:25)*(?:5C|2F|3A|7C)')
}

function ConvertTo-RedactedText {
    param([string]$Text, [System.Collections.IDictionary]$Paths, [string[]]$Names)
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    $terms = Get-CleanTerms -Paths $Paths -Names $Names
    # \x01 marks set-aside text below, so none may come from the text itself.
    $mark = [string][char]1
    # \x02 stands for a name until the end, so a path right after a name starts at it.
    $nameMark = [string][char]2
    $Text = $Text.Replace($mark, '').Replace($nameMark, '')
    $kept = [System.Collections.Generic.List[string]]::new()
    # Kept URLs are set aside first, so no path rule touches them.
    $Text = Edit-Text $Text $script:KeptUrl {
        param($m)
        if (Test-KeptUrl $m) { $kept.Add($m.Value); $mark + ($kept.Count - 1) + $mark } else { $m.Value }
    }
    $leaf = {
        param($m)
        $parts = $m.Value -split ('[\\/]|' + $script:EncodedSeparator)
        $last = $parts[$parts.Length - 1]
        # Only a file name with a listed extension is kept; a directory (even one with a dot) is not.
        if (Test-Text $last $script:KeptLeaf) { '<path>/' + $last } else { '<path>' }
    }
    foreach ($p in $terms.Paths) {
        if ($p.Token -eq '<workspace>') {
            # The workspace keeps its plain relative part, set aside so no path rule touches it.
            $Text = Edit-Text $Text ([regex]::Escape($p.Path) + $script:WorkspaceRest) {
                param($m)
                $kept.Add('<workspace>' + $m.Groups[1].Value.Replace('\', '/')); $mark + ($kept.Count - 1) + $mark
            } -IgnoreCase
        } else {
            # Any other known path is replaced with the path that follows it, keeping only a file name.
            $token = $p.Token
            $Text = Edit-Text $Text ([regex]::Escape($p.Path) + '(?:[\\/]' + $script:PathBody + ')?') {
                param($m)
                if ($m.Length -eq $p.Path.Length) { $token } else { $token + (& $leaf $m).Substring('<path>'.Length) }
            } -IgnoreCase
        }
    }
    # Names become a mark after the known paths (which hold the user's name) and before the other path rules.
    foreach ($n in $terms.Names) {
        $Text = Edit-Text $Text ([regex]::Escape($n)) $nameMark -IgnoreCase
    }
    $Text = Edit-Text $Text $script:AnyPath $leaf
    $Text = Edit-Text $Text '\x01(\d+)\x01' { param($m) $kept[[int]$m.Groups[1].Value] }
    # Any marker a path swallowed is dropped with it; none is left behind.
    $Text = $Text.Replace($mark, '').Replace($nameMark, '<runner>')
    foreach ($n in $terms.Names) {
        $Text = Edit-Text $Text ([regex]::Escape($n)) '<runner>' -IgnoreCase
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
    # The redacted text never holds a backslash, wherever it stands.
    if ($Text.Contains('\')) { throw 'Redaction incomplete (a backslash); no diagnostics written.' }
    # Outside the URLs that would be kept, no drive and no two slashes together may remain.
    # Kept URLs and kept workspace parts (plain segments after <workspace>) are set aside with the same
    # marker the redactor used, so no rule below runs across them.
    $mark = [string][char]1
    $rest = Edit-Text $Text $script:KeptUrl { param($m) if (Test-KeptUrl $m) { $mark } else { $m.Value } }
    $rest = Edit-Text $rest '<workspace>(?:/[A-Za-z0-9_][A-Za-z0-9_.\-]*)*' $mark
    if (Test-Text $rest '(?i)[A-Z]:[^\s\\/"''<>|:\x01]*/') { throw 'Redaction incomplete (a drive path); no diagnostics written.' }
    if (Test-Text $rest $script:EncodedStart) { throw 'Redaction incomplete (an encoded path); no diagnostics written.' }
    if ($rest.Contains('//')) { throw 'Redaction incomplete (a network path); no diagnostics written.' }
    if (Test-Text $rest $script:SlashStart) { throw 'Redaction incomplete (a slash path); no diagnostics written.' }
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
