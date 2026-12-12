#Requires -Version 7.0
<#
.SYNOPSIS
    Publication-boundary sweep for Fuaran-DB.

.DESCRIPTION
    Every tracked file (git ls-files) is swept for terms that do not belong in a public
    repository. Because this repository is public, banned terms are held only as SHA-256 digests
    of their lower-cased word-runs (words joined by one space). No banned term appears in clear
    in this script, and this script is NOT self-excluded: it passes its own sweep.

    Two generic clear rules also run:
      - developer-path: absolute paths from a developer machine;
      - outside-repo-path: ..-relative paths that resolve outside the repository root.

.PARAMETER History
    Also sweep git history.

.PARAMETER SelfTest
    Prove the matcher goes red on synthetic held terms (single word, phrase, hyphenated, dotted)
    and developer paths, and stays green on clean lines.
#>
[CmdletBinding()]
param(
    [switch] $History,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

$maxWords = 4

# Banned terms as SHA-256 (lower-case hex) of the lower-cased word-run (words joined by one space).
$heldDigests = @(
    '00a7b1266d7b47e6a3576073b0ab4ce0abf3f633a57c83ea7c1dbb662afdeff0'
    '01d3a9fb473772541d23c85cf2fbe4025eaf96e7445b8e6e533478a80e043198'
    '06cfa945a61146e848960c9651836b2308dc26835e7ff5458a87cdaeb275bc99'
    '07324a7cedf3d895ad09dfb076d9de60843880ba458c353593b1540329d28647'
    '09164219205ce017b772bead36cd28ce4e2d50138fdef08dbd13c73ea9d044d1'
    '095ac0086d4118c4fb7b05081edb4829ace132bba42b1c3a437f0c7ee28bebd0'
    '106407278c1efca70e684ce6b71dec560fe9c09eae50ac09a1e74e6ef423c75e'
    '11d5aad047f00e43d3277d65b9d414537805d12db8df63e80ee74fe38d2ecb16'
    '132ef8ea5046d6fb70e774a66a8c34777f0d59c97ed762e3800dc367361d0d8d'
    '137b05c8fcd27c223b7682bd736980295e97ce5cc370b27120884115e8a0b887'
    '16060b66a83e1794c4ad38f5e4330b380408c06aada6e4fd42993e8014321d2d'
    '17def17b1d07bcfa5e5f8c6aad3c380cf75ab3152d9e9db56a2a11f325e33368'
    '1dc8f1b0cc2986f6aba46aee638f0c761dcc6564dec366c42fdb69f7b34e3f3e'
    '22a6ec8c51c88e3f610bed2050eb8489cf44543d8aa8c65c85b89b59ea88f3a9'
    '27641d0bc2f497ca3ae2d8f6524f8666cb04dc296be16d113dcab4b8e87be05c'
    '2e39bf3100e8bf5768ba3fdfcbede807d44efd4cd320b4eb14fc85cd35d4b4af'
    '2f5f9966e0e55fc03e63286b9259b439025c36c5a4049118289402db677902a6'
    '30d734b5b68fb7891f92487a488b50f1a17094c7bdad539a449ed52e55c60f94'
    '33c2bcfd465fc400a5d5d728ec9b52d7b333508e6fb7ca48fec1bd3f49746940'
    '37026eccf8899244196f9c9a2c3422daa85c841046afae8740e3ab45363c3ee3'
    '380c397a86313ada7239ad9813bad7f08013a180b15e073c0741e58c2c2e41fa'
    '3c8a265ed56efdbc55888c287af23c7c90d6b87801890161ce90578ac1f2d5c8'
    '41fd678f7daf8fa4c2ccc22c3352bbc98fdad7e0c1d3e29dd5af56c93ffd8e89'
    '451358dc5bc07b42bf8c46b2f58d360ecf31e62a3518e371d94ae5bf51ba5543'
    '479b2c68df39202a8e40b5cda4bbac2d59c674f0528b8da5a5b57b8b6b598ab5'
    '48acaa9318ceaed391672cf877acc2c1c86be3dc58dd319a0fff132b01e6f89f'
    '4cf608a7f40d165a545b6fe7e4b2849935c0687d6de6c0648afd8f08c2ae3ec0'
    '4dc985c918299b72d2460d0261fc3d2e503010bd72ab6b0e1ec4dd6292f9cbfd'
    '52903730d5e4bfd5c2064be0645126ed64f1209cef013bd6768387546ecce5c6'
    '6467a2c522e612521992b557b99b6d91c562a2add3eb17718c19087e2b02fb55'
    '669cfb6969c05c61cd3fc14b284162840ad7f3c8e28db2e7fe2750cb3ba1cb7f'
    '6e5ada18ad769c1df3d20dcc445006072bba5a864a39f6f1651668f7b9485928'
    '77c6249cb0c88f0a278dafd3c11c8377d46c3ad934da06d4f9fc47c05b29310c'
    '7940a1337f26c1a4b9dc942ee383f455f5c4a25b88137e2b49681801ef3db45b'
    '796b8cdd8d8ce06e7762c88962b35fc554396beabb12cdd70325a57a327f47da'
    '79ef59422f4a980c0f663125ceec4cc46515abfe65237894d4f72463cc4cf470'
    '7f1d085285c30cf0e8178aaec98c0c825e7bc484800b1163f9c6143dcd653fcd'
    '7f4b75430d69800a8dec96b6ea232b821df70deee391c80a78a2834fce4f241c'
    '86da303ac98a70f3c460bd66e8bcf603ae45e3f660baa39247ae935fa3a8aa82'
    '88c08bc263f779c1cf712387507ccb761265eff8e9c491c1b90ff49ff2121759'
    '8912ed2aea0e32a29a125e6b11d7bba399679b8145d69627f6cb4a61a9da698c'
    '8b7293f6dd93853c83bf8c87ec5349a41789fa166a9431f108edb538e6fd82fd'
    '92928e3dad91e5ce0bd5566decd8fb4b22433800f787f67ec3cf1d5bbeefe177'
    '98477e22c0a05951de1cf461cd58a47dc2231731dbfa2f9cb777387c941bde2e'
    '9a258f0a0a2c0191fabc12bd114366f3743db65e7ab01ccb77fbdb67b1228f09'
    '9e513d158d44094cc80a20177265289ab3a95c13ff040e49732732ed713f0d01'
    'a7f4d109a4b06a35e50b1514618a31e3b9e530d31eeb877cb8941b339b5ba3c7'
    'a8ed87f38ab933af9bd0f6647cdf816ab396d8a02b31ca2764eee8661423024d'
    'abed0ab2756fbedc02fab9b0e93129d75e8aa17399ff5744331aaf529ef56c3f'
    'ae2954dee918f8706ea4ceb5822bc4decc28a84db202d3b9ff1996e462b470ae'
    'b139129ee467219b36428bc7d718bf0152e5dec00359116ea3f10bcfc22fde7c'
    'b25e44f005112ca73a500b5bd5899477a524419abb67ea3d16f445207d1fa74d'
    'b91747ee086bf5f9ab8c79ed68c0648c47efde80ff47d1f58a2dc773a70f7db4'
    'bc361df77d5a66a5a006e2aff7a9687a5c1f95eb76f0fb233b0cac02faf80e34'
    'ca7d8cce42e8dd45bd50fde4b0b782449225f7698260108a5dfa8e5d2b80a0bd'
    'cb7b7662a26ec926249961d9b83058153de7c5eacca7751b8a05f00ea5020417'
    'cd01e63604d9e62ef77e2ba99c7ccbab00edce458daaceed08282194d86ef3e5'
    'cdf332e4344524b205a04cfa45a3220808c306321013922f3921b2a587405f3c'
    'ceb96fc35b7a230d840c5ef1a9cde962ed12eed6f0c936872d9a8e69f420f298'
    'cf3deef04173f6e3dad65039e8d0f1f4bdf106adb6c722be5bf978af9e3a7525'
    'd0aeaa143439bd0d110b57790e0d949ba13b4be4400edc53506a35540f8ff676'
    'd6ee4b433ee0edea3ab71a68cb14042a919fcb3738d1bb0af38bb1b80d863de4'
    'd9be9b9659b7daf8a1b779f2b6e55ed1e3d9d9873c90387f3c4a0fba699ebc66'
    'da1fe9d9e0a6358ee782d8d86d348eca81a3c443e0e2c6316f6a8e9e9c03f50b'
    'dab909186e6dad9c7dccad795e247b336bbb5485b06b41371e795f8ad5788875'
    'dbba7804cb0912f7ad752fac6b5f82cfa5d268e0bffb2c580926b624d239ca78'
    'de8433f784a020ff54e3c3d4de418afbb53b95be268296a4122cd84f894bb517'
    'e005e6393d89320b41bda5e89a3ac7f55b1d44fc44ef9f81d05675e76bdee266'
    'e5c9eca2b60ba16fa2269e0758634b8ceca138d2dfc070a61e33038d9c6b1015'
    'e62377847bbe2117fbea3a09ac72e59a12572c20ca18ee024fedeaa94ba8525a'
    'ec134bf7bda5122d29862f52ad6b236cf1df33b75f6bf78aa3b1573cf665dbe0'
    'ec33a2997255f0d611146fb2df8f94b0b8aeb0c5e04cad8dc4ed13ef77981d03'
    'ee21f5c1e16ab747f327f621af9fe5f11f292b225091166a953e7a4e3ddb70ec'
    'f0c1a4fadb9a66609ee42c263def3d17f6fcccb008b8da5953a772f092ac6156'
    'f12b5dd5a3edf6902e07b2d652d8d59b6017df4412cde165c13abbd21bb09f80'
    'ff250d5d888230ed4462a40e5cfd5f0c15aa3de40b1107dfebb09e8ca2b78083'
)

$heldId = 'held-term'
$heldWhy = 'a term that does not belong in a public repository (held as a SHA-256 digest)'
$pathId = 'developer-path'
$pathWhy = 'an absolute path from a developer machine'
$pathRegex = [regex]::new('[A-Za-z]:[\\/](repos|Users)[\\/]|/home/[a-z]+/', 'IgnoreCase')
$outsidePathId = 'outside-repo-path'
$outsidePathWhy = 'a relative path that resolves OUTSIDE this repository; it assumes an enclosing layout nothing here enforces'
$relPathRegex = [regex]::new('(?:\.\.[\\/])+[A-Za-z0-9_.\-][A-Za-z0-9_.\-\\/]*')

# ---------------------------------------------------------------------------------------------
# Carried exceptions: file, match (64-hex digest or clear rule id), exact count on HEAD, reason.
# ---------------------------------------------------------------------------------------------
$rWhyCopyright = 'LEGAL ENTITY, NOT A REPOSITORY. The copyright holder in the licence, attribution notice, and package metadata.'
$rWhyDevFeed = 'THE DEVELOPMENT LOOP FOLDER FEED. pack.ps1 defaults to a local folder feed; publication packs into the runner workspace.'
$rWhyDependencyGuard = 'A DEPENDENCY GUARD NAMES WHAT IT REFUSES. DECISIONS D3 and BoundaryTests.fs guard against taking a package family prefix.'
$entityDigest = 'da1fe9d9e0a6358ee782d8d86d348eca81a3c443e0e2c6316f6a8e9e9c03f50b'
$productDigest = 'e005e6393d89320b41bda5e89a3ac7f55b1d44fc44ef9f81d05675e76bdee266'
$localFeedDigest = '479b2c68df39202a8e40b5cda4bbac2d59c674f0528b8da5a5b57b8b6b598ab5'
$carried = @(
    @{ File = 'tests/Fuaran.DB.Tests/BoundaryTests.fs'; Match = $productDigest; Count = 3; Reason = $rWhyDependencyGuard }
    @{ File = 'DECISIONS.md'; Match = $productDigest; Count = 1; Reason = $rWhyDependencyGuard }
    @{ File = 'LICENSE'; Match = $entityDigest; Count = 1; Reason = $rWhyCopyright }
    @{ File = 'NOTICE'; Match = $entityDigest; Count = 2; Reason = $rWhyCopyright }
    @{ File = 'Directory.Build.props'; Match = $entityDigest; Count = 2; Reason = $rWhyCopyright }
    @{ File = 'pack.ps1'; Match = $localFeedDigest; Count = 1; Reason = $rWhyDevFeed }
    @{ File = 'pack.ps1'; Match = $outsidePathId; Count = 1; Reason = $rWhyDevFeed }
)

# Carried HISTORY exceptions: commit (12 hex digits), match (digest or rule id), reason.
$monorepoDigest = '16060b66a83e1794c4ad38f5e4330b380408c06aada6e4fd42993e8014321d2d'
$carriedHistory = @(
    @{ Commit = 'cf0b2f25e012'; Match = $monorepoDigest
        Reason = 'already-published dependency-raise commit message referencing a root version ledger (DECISIONS D14)'
    }
    @{ Commit = '87b331df7aed'; Match = $entityDigest
        Reason = 'already-published Signed-off-by trailer carrying the copyright-holder email domain (DECISIONS D14)'
    }
)

# Historical commits whose pre-migration boundary script diff carried plaintext patterns.
$carriedHistoryFiles = @(
    @{ Commit = '7164d6698e47'; File = 'gates/check-publication-boundary.ps1'; Reason = 'pre-SHA-256 boundary script in published history before digest migration' }
    @{ Commit = '901cd7ace189'; File = 'gates/check-publication-boundary.ps1'; Reason = 'pre-SHA-256 boundary script in published history before digest migration' }
    @{ Commit = '15d053d55d44'; File = 'gates/check-publication-boundary.ps1'; Reason = 'pre-SHA-256 boundary script in published history before digest migration' }
)

# ---------------------------------------------------------------------------------------------
# Compiled word-run SHA-256 matcher.
# ---------------------------------------------------------------------------------------------
if (-not ('BoundarySweep' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

public static class BoundarySweep
{
    static readonly Regex Word = new Regex("[A-Za-z0-9]+", RegexOptions.Compiled);
    static readonly Dictionary<string, string> Cache = new Dictionary<string, string>(StringComparer.Ordinal);

    public static string Digest(string text)
    {
        string d;
        if (!Cache.TryGetValue(text, out d))
        {
            d = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
            Cache[text] = d;
        }
        return d;
    }

    public static List<KeyValuePair<string, int>> Scan(string line, HashSet<string> held, int maxWords)
    {
        var hits = new List<KeyValuePair<string, int>>();
        var words = Word.Matches(line);
        for (int i = 0; i < words.Count; i++)
        {
            var phrase = new StringBuilder();
            for (int n = 0; n < maxWords && i + n < words.Count; n++)
            {
                if (n > 0) phrase.Append(' ');
                phrase.Append(words[i + n].Value.ToLowerInvariant());
                var d = Digest(phrase.ToString());
                if (held.Contains(d)) hits.Add(new KeyValuePair<string, int>(d, words[i].Index + 1));
            }
        }
        return hits;
    }
}
'@
}

$held = [Collections.Generic.HashSet[string]]::new([string[]]$heldDigests)

function Get-Digest([string] $text) { [BoundarySweep]::Digest($text) }

function Get-LineHits([string] $line) {
    foreach ($kv in [BoundarySweep]::Scan($line, $held, $maxWords)) {
        [pscustomobject]@{ Match = $kv.Key; Rule = $heldId; Why = $heldWhy; Column = $kv.Value }
    }
    foreach ($m in $pathRegex.Matches($line)) {
        [pscustomobject]@{ Match = $pathId; Rule = $pathId; Why = $pathWhy; Column = $m.Index + 1 }
    }
}

function Format-Match([string] $match) {
    if ($match.Length -eq 64) { "$heldId $($match.Substring(0, 12))" } else { $match }
}

if ($SelfTest) {
    $a = 'zq' + [Guid]::NewGuid().ToString('N').Substring(0, 10)
    $b = 'zq' + [Guid]::NewGuid().ToString('N').Substring(0, 10)
    [void] $held.Add((Get-Digest $a))
    [void] $held.Add((Get-Digest "$a $b"))
    $drive = 'C' + ':' + '\'
    $cases = @(
        @{ Line = "plain $a here"; Expect = 1 }
        @{ Line = "upper $($a.ToUpperInvariant()) here"; Expect = 1 }
        @{ Line = "dotted Some.$a.Thing"; Expect = 1 }
        @{ Line = "hyphen x-$a-y and under_$($a)_z"; Expect = 2 }
        @{ Line = "phrase $a-$b."; Expect = 2 }
        @{ Line = "path $($drive)Users\someone\x"; Expect = 1 }
        @{ Line = "clean line naming nothing: $b alone"; Expect = 0 }
    )
    $failed = 0
    foreach ($c in $cases) {
        $got = @(Get-LineHits $c.Line).Count
        $ok = $got -eq $c.Expect
        if (-not $ok) { $failed++ }
        Write-Host ("  self-test {0}: expected {1} hit(s), found {2}" -f $(if ($ok) { 'ok  ' } else { 'FAIL' }), $c.Expect, $got)
    }
    if ($held.Count -ne $heldDigests.Count + 2) { Write-Host '  self-test FAIL: the held list is not what the script declares'; $failed++ }
    if ($failed -gt 0) { Write-Host "  RESULT: self-test FAILED ($failed)."; exit 1 }
    Write-Host '  RESULT: self-test passed; the matcher goes red on a held term and stays green on a clean line.'
    exit 0
}

# ---------------------------------------------------------------------------------------------
# Head sweep (NO self-exclusion).
# ---------------------------------------------------------------------------------------------
$binaryExtensions = @('.png', '.jpg', '.jpeg', '.gif', '.ico', '.zip', '.gz', '.pdf', '.woff', '.woff2', '.dll', '.exe', '.pdb', '.nupkg', '.sav')
$rootFull = [IO.Path]::GetFullPath($repoRoot).TrimEnd('\', '/')

Push-Location $repoRoot
try {
    $tracked = @(& git ls-files)
    if ($LASTEXITCODE -ne 0) { throw "git ls-files failed in $repoRoot" }
}
finally { Pop-Location }

if ($tracked.Count -eq 0) {
    Write-Host 'publication boundary: no tracked files, nothing swept (not a pass).'
    exit 1
}

$hits = [Collections.Generic.List[object]]::new()
$scanned = 0
foreach ($rel in $tracked) {
    if ($binaryExtensions -contains [IO.Path]::GetExtension($rel).ToLowerInvariant()) { continue }
    $full = Join-Path $repoRoot $rel
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $lines = [IO.File]::ReadAllLines($full)
    $scanned++
    $fileDir = Split-Path -Parent $full
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        foreach ($h in @(Get-LineHits $line)) {
            $hits.Add([pscustomobject]@{ File = $rel; Line = $i + 1; Column = $h.Column; Match = $h.Match; Why = $h.Why })
        }
        foreach ($m in $relPathRegex.Matches($line)) {
            $candidate = $m.Value.TrimEnd('\', '/', '"', "'", ')', ',', ';')
            $resolved = $null
            try { $resolved = [IO.Path]::GetFullPath((Join-Path $fileDir $candidate)).TrimEnd('\', '/') } catch { }
            if ($null -ne $resolved -and -not ($resolved -eq $rootFull -or
                    $resolved.StartsWith($rootFull + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase))) {
                $hits.Add([pscustomobject]@{ File = $rel; Line = $i + 1; Column = $m.Index + 1; Match = $outsidePathId; Why = $outsidePathWhy })
            }
        }
    }
}

$defects = [Collections.Generic.List[string]]::new()
$carriedKeys = @{}
foreach ($e in $carried) { $carriedKeys["$($e.File)|$($e.Match)"] = $e }

Write-Host ''
Write-Host '=== Publication boundary ====================================================='
Write-Host "  $($heldDigests.Count) digest-held terms and 2 clear rules over $scanned tracked file(s) (no self-exclusion)."
Write-Host "  CARRIED EXCEPTIONS ($($carried.Count)), printed on every run:"
foreach ($e in $carried) {
    $sites = @($hits | Where-Object { $_.File -eq $e.File -and $_.Match -eq $e.Match })
    Write-Host "    $($e.File) [$(Format-Match $e.Match)] x$($e.Count): lines $(($sites | ForEach-Object { $_.Line }) -join ', ')"
    Write-Host "      $($e.Reason)"
    if ($sites.Count -eq 0) {
        $defects.Add("STALE carried entry: $($e.File) [$(Format-Match $e.Match)] expects $($e.Count) and there are none; remove it")
    }
    elseif ($sites.Count -ne $e.Count) {
        $defects.Add("carried entry COUNT MOVED: $($e.File) [$(Format-Match $e.Match)] carries $($e.Count), found $($sites.Count)")
    }
}

$uncovered = @($hits | Where-Object { -not $carriedKeys.ContainsKey("$($_.File)|$($_.Match)") })
foreach ($h in ($uncovered | Sort-Object File, Line, Column)) {
    Write-Host "  VIOLATION $($h.File):$($h.Line):$($h.Column) [$(Format-Match $h.Match)]"
    Write-Host "    $($h.Why)"
}
foreach ($d in $defects) { Write-Host "  CARRIED-LIST DEFECT: $d" }

$historyFailed = $false
if ($History) {
    Push-Location $repoRoot
    try {
        $commits = @(& git rev-list --all)
        if ($LASTEXITCODE -ne 0) { throw 'git rev-list failed' }
        $raw = & git -c core.quotepath=off log --all -p -m --no-color --no-ext-diff --format='%x1e%H%n%B%x1f'
        if ($LASTEXITCODE -ne 0) { throw 'git log failed' }
    }
    finally { Pop-Location }

    $historyFileSet = @{}
    foreach ($hf in $carriedHistoryFiles) {
        $historyFileSet["$($hf.Commit)|$($hf.File)"] = $hf
    }

    $historyHits = [Collections.Generic.List[object]]::new()
    $current = ''; $file = ''; $inMessage = $false; $linesRead = 0; $messagesRead = 0
    foreach ($line in $raw) {
        if ($line.Length -gt 0 -and $line[0] -eq [char]0x1e) {
            $current = $line.Substring(1, 12); $inMessage = $true; $file = ''; $messagesRead++; continue
        }
        if ($inMessage) {
            if ($line.Contains([string][char]0x1f)) { $inMessage = $false; $line = $line.Replace([string][char]0x1f, '') }
            foreach ($h in @(Get-LineHits $line)) {
                $historyHits.Add([pscustomobject]@{ Commit = $current; File = '(message)'; Match = $h.Match })
            }
            continue
        }
        if ($line.StartsWith('+++ ')) { $file = if ($line -match '^\+\+\+ b/(.*)$') { $Matches[1] } else { '' }; continue }
        if (-not $line.StartsWith('+')) { continue }
        if ($historyFileSet.ContainsKey("$current|$file")) { continue }
        $linesRead++
        foreach ($h in @(Get-LineHits $line.Substring(1))) {
            if (-not $carriedKeys.ContainsKey("$file|$($h.Match)")) {
                $historyHits.Add([pscustomobject]@{ Commit = $current; File = $file; Match = $h.Match })
            }
        }
    }

    Write-Host ''
    Write-Host "  HISTORY: $($commits.Count) commit(s) reachable from every ref; $messagesRead message(s) and $linesRead added line(s) swept."
    if ($carriedHistoryFiles.Count -gt 0) {
        Write-Host "  CARRIED PRE-DIGEST HISTORY FILES ($($carriedHistoryFiles.Count)):"
        foreach ($hf in $carriedHistoryFiles) {
            Write-Host "    $($hf.Commit) $($hf.File): $($hf.Reason)"
        }
    }
    Write-Host "  CARRIED HISTORY EXCEPTIONS ($($carriedHistory.Count)):"
    foreach ($e in $carriedHistory) {
        $sites = @($historyHits | Where-Object { $_.Commit -eq $e.Commit -and $_.Match -eq $e.Match })
        Write-Host "    $($e.Commit) [$(Format-Match $e.Match)] x$($sites.Count): $($e.Reason)"
        if ($sites.Count -eq 0) {
            Write-Host "  CARRIED-LIST DEFECT: STALE history entry $($e.Commit) [$(Format-Match $e.Match)]; remove it"
            $historyFailed = $true
        }
    }
    $open = @($historyHits | Where-Object { $h = $_; -not ($carriedHistory | Where-Object { $_.Commit -eq $h.Commit -and $_.Match -eq $h.Match }) })
    foreach ($h in $open) { Write-Host "  HISTORY VIOLATION $($h.Commit) $($h.File) [$(Format-Match $h.Match)]" }
    if ($commits.Count -eq 0 -or $messagesRead -eq 0 -or $linesRead -eq 0) {
        Write-Host '  HISTORY: nothing was read, which is not a pass.'
        $historyFailed = $true
    }
    $historyFailed = $historyFailed -or ($open.Count -gt 0)
}

Write-Host ''
if ($uncovered.Count -gt 0 -or $defects.Count -gt 0 -or $historyFailed) {
    Write-Host '  RESULT: FAILED. Remove the term at each site above, or, if it genuinely cannot be removed,'
    Write-Host '  add an itemised entry to $carried in this script saying why.'
    Write-Host '=============================================================================='
    exit 1
}
Write-Host "  RESULT: clean. 0 violations; $($carried.Count) carried exception(s) listed above$(if ($History) { '; history clean' })."
Write-Host '=============================================================================='
exit 0
