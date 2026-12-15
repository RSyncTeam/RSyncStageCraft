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

# The URLs the fixtures expect to be kept; nothing else may hold "letter, colon, slash".
$keptUrls = @('http://127.0.0.1:5000/kept/url', 'https://example.invalid/kept')

function Test-Clean([string]$Text) {
    # An independent check that uses none of the script's patterns. Every synthetic
    # directory holds the word "marker", so any directory text a redactor left behind
    # is found, whatever the path's form. Returns why the text is not clean, or $null.
    foreach ($p in $pathValues) { if ($Text.IndexOf($p.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase) -ge 0) { return 'a known path survived' } }
    foreach ($n in $names) { if ($Text.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return 'a name survived' } }
    if ($Text.IndexOf('marker', [StringComparison]::OrdinalIgnoreCase) -ge 0) { return 'directory text survived' }
    $rest = $Text
    foreach ($u in $keptUrls) { $rest = $rest.Replace($u, '') }
    if ($Text.Contains('\')) { return 'a backslash survived' }
    if ($rest -match '[A-Za-z]:[^\s]*[\\/]') { return 'a drive path survived' }
    if ($rest.Contains('//')) { return 'a network path survived' }
    return $null
}

function Assert-Clean([string]$Text, [string]$Label) {
    $why = Test-Clean $Text
    if ($why) { Fail "$Label ($why)" }
}

try {
    # 1. Every kind of identifying text, in names, messages and stack traces, is redacted; useful text is kept.
    $everything = @()
    foreach ($key in $paths.Keys) {
        $p = $paths[$key]
        if (-not $p) { continue }
        $everything += "$p\tests\Sample.cs:line 12"
        if ($key -eq '<workspace>') {
            $everything += ($p.ToUpperInvariant() + '/lower/Case.cs')
            $everything += "$p\tests\Deep\Dir\File.cs:line 9"
            # A workspace path climbing out with "..": only the plain part is kept.
            $everything += "$p\..\..\Secret-marker\x"
            $everything += "$p/../Secret-marker/x"
        } else {
            # Directory text after any other known path, with either slash, is not kept.
            $everything += ($p.ToUpperInvariant() + '/lower-marker/Case.cs')
            $everything += "$p\Secret-marker\Case2.cs"
        }
    }
    foreach ($n in $names) { $everything += "host $n, $($n.ToUpperInvariant()), x$($n.ToLowerInvariant())x" }
    $everything += 'P:\elsewhere-marker\folder-marker\Leaf.dll'
    $everything += 'file:///P:/elsewhere-marker/uri-marker/Leaf2.txt'
    $everything += '\\synthserver-marker\share-marker\folder-marker\Leaf3.log'
    $everything += 'gluedP:\elsewhere-marker\Leaf4.cs'
    # A drive glued to a word with a forward slash, and a path with spaces: both fully redacted.
    $everything += 'prefixP:/private-marker/folder-marker/Leaf5.txt'
    $everything += 'P:\Private Marker Folder\Surname Marker\Leaf6.txt'
    $everything += '   at Sample.Stack() in P:\Spaced Marker Dir\SurnameMarker\Stack.cs:line 7'
    $everything += 'prefixP:\private-marker\Leaf7.cs'
    $everything += 'P:\Dir Marker\John.SurnameMarker'
    $everything += 'Q:\Users\SYNTHU~1\AppData\Local\Temp\marker-dir\file'
    $everything += 'prefixC://marker-host/share-marker/Leaf8.txt'
    $everything += 'notaschemehttp://marker-host/Leaf9.txt'
    # An apostrophe inside a path, forward-slash and extended network paths, scheme-like words, a URL holding a drive.
    $everything += "'P:\Users-marker\O'Brien-marker\docs-marker\Leaf11.txt'"
    $everything += '//server-marker/share-marker/Surname-marker/Leaf12.txt'
    $everything += '\\?\P:\Extended-marker\Leaf14.txt'
    $everything += 'wC://Users-marker/x-marker/dir-marker'
    $everything += 'httpX://marker-host/dir-marker'
    $everything += 'x_http://marker-host/Leaf15.txt'
    $everything += 'http://host-marker/C:/Users-marker/Leaf13.txt'
    # A drive glued to the end of a URL, unlisted schemes, mixed and tripled slashes, relative paths.
    $everything += 'http://host-marker/x?p=C:\Users-marker\Secret Dir-marker\f'
    $everything += 's3://bucket-marker/dir-marker'
    $everything += '\/server-marker/share-marker/dir-marker'
    $everything += '/\server-marker\share-marker\dir-marker'
    $everything += '///server-marker/share-marker/dir-marker'
    $everything += 'C:dir-marker\sub-marker\Leaf16.txt'
    $everything += 'see dir-marker\Leaf17.txt'
    # A kept URL glued to a word before a backslash, and drive-less forward-slash paths.
    $everything += 'http://h/x?p=Secret-marker\Users-marker\f'
    $everything += 'http://h/C:dir-marker\sub-marker\f'
    $everything += '/c/Users-marker/x-marker/Leaf18.txt'
    $everything += 'see /Users-marker/Secret-marker/f'
    # A drive-relative path with forward slashes; slash paths after other characters or with a spaced first segment.
    $everything += 'C:dir-marker/sub-marker/Leaf19.txt'
    $everything += '[/d/a-marker/_temp-marker/x/f]'
    $everything += '`/c/Users-marker/x/f`'
    $everything += '-I/opt-marker/x-marker/y'
    $everything += '~/dir-marker/x'
    $everything += (([string][char]0x00B7) * 3 + '/sub-marker/secret-marker/f')
    $everything += 'see /Program Files-marker/secret-marker/dir'
    # Percent-encoded paths, outside and inside URLs, and a drive-relative path inside a URL.
    $everything += 'see D%3A%5Ca-marker%5CLeaf20.txt'
    $everything += 'see %5C%5Cserver-marker%5Cshare-marker%5Cx'
    $everything += 'http://h/?p=C:%5CUsers-marker%5CSecret-marker%5Cx'
    $everything += 'http://h/C:dir-marker/sub-marker/secret'
    # A drive glued inside a URL; encoded separators with a real colon, alone, before a word or twice encoded;
    # and slash paths right after an angle bracket.
    $everything += 'http://h/?p=%22C:/Users-marker/Leaf21.txt'
    $everything += 'http://h/prefixP:/private-marker/folder-marker/Leaf.txt'
    $everything += 'see C:%5CUsers-marker%5CLeaf22.txt'
    $everything += 'see C:%2FUsers-marker%2Fx'
    $everything += 'see %2Fhome-marker%2Fx'
    $everything += 'see dir-marker%5Csecret'
    $everything += 'see D%253A%255Cdir-marker%255CLeaf24.txt'
    $everything += '<Path>/a-marker/file</Path>'
    $everything += 'x>/home-marker/secret'
    # More drives and paths inside URLs, a spaced slash path after an angle bracket, and one after a name.
    $everything += 'http://h/?p=%22C:Users-marker/secret'
    $everything += 'http://h/x_C:dir-marker/sub/secret'
    $everything += 'http://h/?p=//server-marker/share'
    $everything += 'http://h/?p=C%7C/Users-marker/x'
    $everything += '<P>/Program Files-marker/secret</P>'
    $everything += "$($names[0])/Program Files-marker/secret"
    # A path ends where a kept URL begins on the same line.
    $everything += 'P:\dir-marker\Leaf10.txt http://127.0.0.1:5000/kept/url'
    # The independent check is not vacuous: it finds every fixture before redaction.
    foreach ($e in $everything) { if (-not (Test-Clean $e)) { Fail 'the independent check finds each unredacted fixture' } }
    $everything += $keptUrls
    $everything += 'ratio 1/2 or 3/4 kept'
    # Clean lines with a slash word before a kept URL or a kept workspace part, then a later slash.
    $everything += 'POST /sync failed: http://127.0.0.1:5000/kept/url returned 400 (text/plain)'
    $everything += "Copy /Y $($paths['<workspace>'])\src\a.cs to out/"
    # One case per line: a path runs to the end of its line.
    $mixed = $everything -join "`n"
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
    if ($text -notmatch [regex]::Escape('<workspace>/tests/Sample.cs:line 42')) { Fail 'a repository path keeps its relative part and line' }
    if ($text -notmatch [regex]::Escape('<path>/Leaf.dll') -or $text -notmatch [regex]::Escape('<path>/Leaf3.log') -or $text -notmatch [regex]::Escape('<path>/Leaf2.txt')) { Fail 'other paths keep only their last segment' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf4.cs') + '$')) { Fail 'a drive path glued to a word is redacted with the word' }
    if ($text -notmatch [regex]::Escape('prefix<path>/Leaf5.txt')) { Fail 'a drive glued to a word with a forward slash is redacted' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf6.txt') + '$')) { Fail 'a path with spaces is redacted whole' }
    if ($text -notmatch [regex]::Escape('   at Sample.Stack() in <path>/Stack.cs:line 7')) { Fail 'a stack frame with a spaced path keeps its file and line only' }
    if ($text -notmatch ('(?m)^<path>$')) { Fail 'a directory, even one with a dot, is not kept' }
    foreach ($u in $keptUrls) { if ($text.IndexOf($u, [StringComparison]::Ordinal) -lt 0) { Fail 'listed URLs are kept' } }
    if ($text -notmatch ('(?m)^' + [regex]::Escape("'<path>/Leaf11.txt'") + '$')) { Fail 'a path holding an apostrophe is redacted whole' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf12.txt') + '$')) { Fail 'a forward-slash network path is redacted whole' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf14.txt') + '$')) { Fail 'an extended-length path is redacted whole' }
    if ($text -notmatch ('(?m)^w<path>$') -or $text -notmatch ('(?m)^http<path>$')) { Fail 'a drive after a scheme-like word is redacted' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('htt<path>/Leaf13.txt') + '$')) { Fail 'a URL holding a drive is not kept' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf10.txt http://127.0.0.1:5000/kept/url') + '$')) { Fail 'a path ends where a kept URL begins' }
    if ($text -notmatch ('(?m)^htt<path>$')) { Fail 'a URL ending in a drive is not kept' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<workspace><path>') + '$')) { Fail 'a workspace path climbing out is cut where it climbs' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf18.txt') + '$') -or $text -notmatch ('(?m)^see <path>$')) { Fail 'drive-less forward-slash paths are redacted' }
    if ($text -notmatch ('(?m)^' + [regex]::Escape('<path>/Leaf19.txt') + '$')) { Fail 'a drive-relative path with forward slashes is redacted' }
    foreach ($line in @('[<path>', '`<path>', '-I<path>', '~<path>', (([string][char]0x00B7) * 3 + '<path>'))) {
        if ($text -notmatch ('(?m)^' + [regex]::Escape($line) + '$')) { Fail 'slash paths after other characters are redacted' }
    }
    if ($text -notmatch [regex]::Escape('<workspace>/tests/Deep/Dir/File.cs:line 9')) { Fail 'a deep workspace path is kept and passes the guard' }
    if ($text -notmatch [regex]::Escape('ratio 1/2 or 3/4 kept')) { Fail 'plain text with single slashes is kept' }
    if ($text -notmatch [regex]::Escape('POST /sync failed: http://127.0.0.1:5000/kept/url returned 400 (text/plain)') -or
        $text -notmatch [regex]::Escape('Copy /Y <workspace>/src/a.cs to out/')) { Fail 'a slash word before a kept URL or workspace part is kept and passes the guard' }
    if ($text -notmatch '(?m)^see <path>/Leaf20\.txt$' -or $text -notmatch '(?m)^see <path>$') { Fail 'percent-encoded paths are redacted' }
    if ($text -notmatch '(?m)^htt<path>/Leaf21\.txt$' -or $text -notmatch '(?m)^see <path>/Leaf22\.txt$' -or $text -notmatch '(?m)^see <path>/Leaf24\.txt$' -or $text -notmatch '(?m)^<Path><path></Path>$' -or $text -notmatch '(?m)^x><path>$' -or $text -notmatch '(?m)^<P><path></P>$' -or $text -notmatch '(?m)^<runner><path>$') { Fail 'glued drives in URLs, encoded separators and slash paths after an angle bracket are redacted' }
    if ($text -notmatch ('(?m)^s3:<path>$') -or $text -notmatch ('(?m)^<path>/Leaf16.txt$') -or $text -notmatch ('(?m)^see <path>/Leaf17.txt$')) { Fail 'unlisted schemes and relative paths are redacted' }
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
        @{ Label = 'a drive path glued to a word'; Text = 'leftP:\x right' },
        @{ Label = 'a drive path glued to a word with a forward slash'; Text = 'prefixP:/private/folder/Leaf.txt' },
        @{ Label = 'a path with spaces'; Text = 'P:\Private Folder\Surname\Leaf.txt' },
        @{ Label = 'a glued drive followed by two slashes'; Text = 'prefixC://host/share' },
        @{ Label = 'a scheme-like word that is not a listed scheme'; Text = 'xhttp://host/x' },
        @{ Label = 'a path holding an apostrophe'; Text = "'P:\a\O'Brien\b.txt'" },
        @{ Label = 'a forward-slash network path'; Text = 'see //server/share/x' },
        @{ Label = 'a drive after a scheme-like word'; Text = 'wC://Users/x' },
        @{ Label = 'a URL holding a drive'; Text = 'http://host/C:/x' },
        @{ Label = 'a listed scheme glued to a word'; Text = 'x_http://host/x' },
        @{ Label = 'a URL ending in a drive'; Text = 'http://host/x?p=C:\Users\Secret Dir\f' },
        @{ Label = 'an unlisted scheme'; Text = 's3://bucket/dir' },
        @{ Label = 'mixed slashes'; Text = 'see \/server/share' },
        @{ Label = 'three slashes'; Text = 'see ///server/share' },
        @{ Label = 'a drive-relative path'; Text = 'C:dir\sub' },
        @{ Label = 'a relative path'; Text = 'dir\sub' },
        @{ Label = 'a drive-less forward-slash path'; Text = 'see /c/Users/x' },
        @{ Label = 'a drive-relative path with forward slashes'; Text = 'C:dir/sub/secret' },
        @{ Label = 'a slash path after a bracket'; Text = '[/d/a/x/f]' },
        @{ Label = 'a slash path after a letter'; Text = '-I/opt/x/y' },
        @{ Label = 'a slash path with a spaced first segment'; Text = 'see /Program Files/secret/dir' },
        @{ Label = 'a percent-encoded drive path'; Text = 'see D%3A%5Ca%5Cx' },
        @{ Label = 'a percent-encoded network path'; Text = 'see %5C%5Cserver%5Cshare' },
        @{ Label = 'a URL holding an encoded drive path'; Text = 'http://h/?p=C:%5CUsers%5Cx' },
        @{ Label = 'a URL holding a drive-relative path'; Text = 'http://h/C:dir/sub' },
        @{ Label = 'a URL holding a drive glued to the text before it'; Text = 'http://h/?p=%22C:/Users/x' },
        @{ Label = 'a drive with encoded backslashes'; Text = 'see C:%5CUsers%5Cx' },
        @{ Label = 'a single encoded slash'; Text = 'see %2Fhome%2Fx' },
        @{ Label = 'a word before an encoded backslash'; Text = 'see dir%5Csecret' },
        @{ Label = 'a twice-encoded path'; Text = 'see D%253A%255Cx' },
        @{ Label = 'a slash path after an angle bracket'; Text = '<Path>/a/file</Path>' },
        @{ Label = 'a URL holding a drive-relative path glued to the text before it'; Text = 'http://h/?p=%22C:Users/me/x' },
        @{ Label = 'a URL holding a network path in its query'; Text = 'http://h/?p=//server/share' },
        @{ Label = 'a URL holding an encoded pipe drive'; Text = 'http://h/?p=C%7C/Users/x' },
        @{ Label = 'a slash path with spaces after an angle bracket'; Text = '<P>/Program Files/secret</P>' }
    )
    foreach ($case in $cases) {
        $threw = $false
        try { Assert-RedactedText -Text $case.Text -Paths $paths -Names $names } catch { $threw = $true }
        if (-not $threw) { Fail "the guard refuses $($case.Label)" }
    }
    Assert-RedactedText -Text 'clean POST /sync failed: http://127.0.0.1:5000/x returned 400 (text/plain) Copy /Y <workspace>/src/a.cs to out/ <workspace>/tests/Deep/Sample.cs:line 4 ratio 1/2 <path>/Leaf.dll <runner> http://127.0.0.1:5000/x https://a.invalid/b ws://c/d wss://e/f ftp://g/h <path>/Leaf.txt http://127.0.0.1:5000/kept/url' -Paths $paths -Names $names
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
