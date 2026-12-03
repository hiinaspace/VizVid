<#
.SYNOPSIS
  Read-only report on why VCC or ALCOM doesn't offer the VizVid loudness fork.

.DESCRIPTION
  Collects the Creator Companion version, its package settings, its cached copies of the
  VizVid listings, what the listings serve right now, recent VCC log lines about VizVid,
  and which VizVid version each known project has. Nothing is changed. The report is
  printed and saved as vcc-doctor-report.txt on the Desktop; it includes folder paths,
  which contain your Windows user name.

  Run it from a PowerShell window:
    powershell -ExecutionPolicy Bypass -File .\vcc-doctor.ps1
  or for one project:
    powershell -ExecutionPolicy Bypass -File .\vcc-doctor.ps1 -Project "F:\unity\worlds\myworld"

  Source: https://github.com/hiinaspace/VizVid/blob/loudness-gain/listing/vcc-doctor.ps1
#>
param([string]$Project = "")

$ErrorActionPreference = "Continue"
$Pkg = "idv.jlchntoz.vvmw"
$Canary = "io.github.hiinaspace.vizvid-listing-check"
$ForkUrl = "https://hiinaspace.github.io/VizVid/index.json"
$UpstreamUrl = "https://xtlcdn.github.io/vpm/index.json"
$out = New-Object System.Collections.Generic.List[string]
function Say([string]$s = "") { $out.Add($s); Write-Host $s }
function Head([string]$s) { Say ""; Say "== $s ==" }
$hints = New-Object System.Collections.Generic.List[string]

# Version strings like 1.8.4-loudness.2; compare by numeric core, then pre-release ids (semver).
function SemverKey([string]$v) {
  $core, $pre = $v.Split("+")[0].Split("-", 2)
  $nums = $core.Split(".") | ForEach-Object { [int]$_ }
  return @{ nums = $nums; pre = $pre }
}
function Compare-Semver([string]$a, [string]$b) {
  $x = SemverKey $a; $y = SemverKey $b
  for ($i = 0; $i -lt 3; $i++) { if ($x.nums[$i] -ne $y.nums[$i]) { return [Math]::Sign($x.nums[$i] - $y.nums[$i]) } }
  if (-not $x.pre -and -not $y.pre) { return 0 }
  if (-not $x.pre) { return 1 }; if (-not $y.pre) { return -1 }
  $xa = $x.pre.Split("."); $ya = $y.pre.Split(".")
  for ($i = 0; $i -lt [Math]::Min($xa.Count, $ya.Count); $i++) {
    $xn = 0; $yn = 0
    $xi = [int]::TryParse($xa[$i], [ref]$xn); $yi = [int]::TryParse($ya[$i], [ref]$yn)
    if ($xi -and $yi) { if ($xn -ne $yn) { return [Math]::Sign($xn - $yn) } }
    elseif ($xi) { return -1 } elseif ($yi) { return 1 }
    else { $c = [string]::CompareOrdinal($xa[$i], $ya[$i]); if ($c -ne 0) { return [Math]::Sign($c) } }
  }
  return [Math]::Sign($xa.Count - $ya.Count)
}
function Top([string[]]$vs, [int]$n = 4) {
  $l = New-Object System.Collections.Generic.List[string]; $vs | ForEach-Object { $l.Add($_) }
  $l.Sort([Comparison[string]] { param($a, $b) Compare-Semver $b $a })
  return ($l | Select-Object -First $n) -join ", "
}
function ListingOf($obj) { if ($obj.PSObject.Properties.Name -contains "repo" -and $obj.repo) { return $obj.repo } return $obj }
function VersionsIn($listing, [string]$id) {
  if (-not $listing.packages) { return @() }
  $p = $listing.packages.PSObject.Properties[$id]
  if (-not $p -or -not $p.Value.versions) { return @() }
  return @($p.Value.versions.PSObject.Properties.Name)
}

Say "vcc-doctor for the VizVid loudness fork, $(Get-Date -Format s)"
Say "PowerShell $($PSVersionTable.PSVersion), $([Environment]::OSVersion.VersionString)"

Head "Creator Companion / ALCOM installs"
$exeCandidates = @(
  "$env:LOCALAPPDATA\Programs\VRChat Creator Companion\CreatorCompanion.exe",
  "$env:ProgramFiles\VRChat Creator Companion\CreatorCompanion.exe",
  "${env:ProgramFiles(x86)}\VRChat Creator Companion\CreatorCompanion.exe",
  "$env:LOCALAPPDATA\Programs\ALCOM\ALCOM.exe", "$env:ProgramFiles\ALCOM\ALCOM.exe"
)
$found = $false
foreach ($e in $exeCandidates) {
  if (Test-Path $e) { $vi = (Get-Item $e).VersionInfo; Say "$e  file=$($vi.FileVersion) product=$($vi.ProductVersion)"; $found = $true }
}
$uninst = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*", "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*", "HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue |
  Where-Object { $_.DisplayName -match "Creator Companion|ALCOM|vrc-get" }
foreach ($u in $uninst) { Say "registered: $($u.DisplayName) $($u.DisplayVersion) at $($u.InstallLocation)"; $found = $true }
if (-not $found) { Say "No VCC or ALCOM install found in the usual places." }

$vccDir = "$env:LOCALAPPDATA\VRChatCreatorCompanion"
Head "Settings ($vccDir)"
$settings = $null
if (Test-Path "$vccDir\settings.json") {
  $settings = Get-Content "$vccDir\settings.json" -Raw | ConvertFrom-Json
  Say "showPrereleasePackages: $($settings.showPrereleasePackages)"
  if (-not $settings.showPrereleasePackages) { $hints.Add("Pre-release packages are OFF. Every fork version (1.8.4-loudness.N) is a pre-release, so VCC hides them. Turn on Settings > Packages > Show Pre-Release Packages.") }
  Say "userRepos:"
  $forkRepo = $null
  foreach ($r in @($settings.userRepos)) {
    if (-not $r) { continue }
    Say "  - $($r.name) | id=$($r.id) | url=$($r.url) | localPath=$($r.localPath)"
    if ($r.url -match "hiinaspace\.github\.io/VizVid") { $forkRepo = $r }
  }
  if (-not $forkRepo) { $hints.Add("The fork listing $ForkUrl is not in settings.json userRepos. Add it under Settings > Packages > Add Repository.") }
  elseif ($forkRepo.url -ne $ForkUrl) { $hints.Add("The fork listing was added as '$($forkRepo.url)', not exactly '$ForkUrl'. Remove it and add the exact URL.") }
  $other = $settings.PSObject.Properties | Where-Object { $_.Name -notin @("userRepos", "userProjects", "unityEditors", "preferredUnityEditors", "showPrereleasePackages") }
  Say "other keys: $(($other | ForEach-Object { $_.Name + '=' + ($(if ($_.Value -is [string] -or $_.Value -is [bool] -or $_.Value -is [int]) { $_.Value } else { '...' })) }) -join '; ')"
} else { Say "No settings.json (VCC never ran for this Windows user?)" }
foreach ($f in @("settings_extended.json")) {
  if (Test-Path "$vccDir\$f") { Say "$f :"; Get-Content "$vccDir\$f" -Raw | ForEach-Object { Say $_ } }
}

Head "VCC's cached listings ($vccDir\Repos)"
$cachedFork = $null
if (Test-Path "$vccDir\Repos") {
  foreach ($f in Get-ChildItem "$vccDir\Repos" -Filter *.json) {
    try { $l = ListingOf (Get-Content $f.FullName -Raw | ConvertFrom-Json) } catch { Say "  $($f.Name): unreadable JSON ($($_.Exception.Message))"; continue }
    $vv = VersionsIn $l $Pkg; $cn = VersionsIn $l $Canary
    $line = "  $($f.Name)  $($f.LastWriteTime.ToString('s'))  id=$($l.id) url=$($l.url)"
    if ($vv.Count) { $line += "  VizVid: $(Top $vv)" }
    if ($cn.Count) { $line += "  canary: $($cn -join ',')" }
    Say $line
    if ($l.url -match "hiinaspace\.github\.io/VizVid" -or $l.id -eq "io.github.hiinaspace.vizvid") { $cachedFork = $l; $cachedForkFile = $f }
  }
  $cachedWithVizVid = @(Get-ChildItem "$vccDir\Repos" -Filter *.json | Where-Object { try { (VersionsIn (ListingOf (Get-Content $_.FullName -Raw | ConvertFrom-Json)) $Pkg).Count -gt 0 } catch { $false } })
  if ($cachedFork -and $cachedWithVizVid.Count -gt 1) {
    $hints.Add("More than one listing offers VizVid. VCC (seen in 2.4.5) then shows only ONE listing's VizVid versions, usually upstream's, so 1.8.4-loudness.N never appears even with pre-releases on. Workaround: in Manage Project, open 'Selected Repos', untick 'Explosive Theorem Lab. Metaverse Division', update VizVid to the newest 1.8.4-loudness.N, then tick it again. VCC still finds the two dependencies from the unticked listing.")
  }
  if (-not $cachedFork) { $hints.Add("VCC has no cached copy of the fork listing. It hasn't fetched it, or the fetch failed (see the log lines below).") }
  elseif (-not (VersionsIn $cachedFork $Pkg).Count) { $hints.Add("VCC's cached fork listing ($($cachedForkFile.Name)) has no VizVid versions. Press Refresh in Manage Project, or delete that file and reopen VCC.") }
} else { Say "No Repos folder." }

Head "Live listings"
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}
foreach ($u in @($ForkUrl, $UpstreamUrl)) {
  try {
    $l = Invoke-RestMethod -Uri $u -UseBasicParsing -TimeoutSec 20
    Say "$u : id=$($l.id) VizVid: $(Top (VersionsIn $l $Pkg)) canary: $((VersionsIn $l $Canary) -join ',')"
  } catch { Say "$u : FETCH FAILED: $($_.Exception.Message)"; $hints.Add("This PC can't fetch $u ($($_.Exception.Message)). VCC can't either; check proxy, antivirus or DNS.") }
}

Head "VCC log lines about VizVid, the fork, or errors"
$logDirs = @("$vccDir\Logs", "$vccDir\logs") | Where-Object { Test-Path $_ }
foreach ($d in $logDirs) {
  $logs = Get-ChildItem $d -File | Sort-Object LastWriteTime -Descending | Select-Object -First 3
  foreach ($lf in $logs) {
    Say "-- $($lf.Name) ($($lf.LastWriteTime.ToString('s')))"
    Select-String -Path $lf.FullName -Pattern "hiinaspace|vvmw|VizVid|xtlcdn|ERR|Exception|Failed" -ErrorAction SilentlyContinue |
      Where-Object { $_.Line -notmatch "Starting a repo refresh|Loading repo data from|Loaded listing data from JSON" } |
      Select-Object -Last 20 | ForEach-Object { Say ("   " + $_.Line.Trim()) }
  }
}
if (-not $logDirs) { Say "No Logs folder found under $vccDir." }

Head "Projects with VizVid"
$projects = @()
if ($Project) { $projects += $Project }
elseif ($settings -and $settings.userProjects) { $projects += @($settings.userProjects) }
if (Test-Path "$vccDir\vcc.liteDb") { Say "(VCC also keeps a project list in vcc.liteDb; pass -Project <folder> if yours is missing below.)" }
foreach ($p in $projects) {
  if (-not $p -or -not (Test-Path $p)) { continue }
  $vm = Join-Path $p "Packages\vpm-manifest.json"; $pj = Join-Path $p "Packages\$Pkg\package.json"
  $dep = $null; $lock = $null; $inst = $null
  if (Test-Path $vm) { $m = Get-Content $vm -Raw | ConvertFrom-Json; $dep = $m.dependencies.$Pkg.version; $lock = $m.locked.$Pkg.version }
  if (Test-Path $pj) { $inst = Get-Content $pj -Raw | ConvertFrom-Json }
  if (-not $dep -and -not $lock -and -not $inst) { if ($Project) { Say "$p : no VizVid" }; continue }
  Say "$p"
  Say "   vpm-manifest dependency=$dep locked=$lock; installed package.json: $($inst.displayName) $($inst.version)"
  $ver = Join-Path $p "ProjectSettings\ProjectVersion.txt"
  if (Test-Path $ver) { Say "   $((Get-Content $ver | Select-Object -First 1))" }
  $other = Get-ChildItem (Join-Path $p "Assets") -Recurse -Filter "Core.cs" -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match "VVMW" }
  foreach ($o in $other) { Say "   another VizVid copy under Assets: $($o.DirectoryName)" }
}

Head "Verdict"
if ($hints.Count -eq 0) { Say "Nothing obviously wrong found. Send this whole report to Hiina." }
foreach ($h in $hints) { Say "* $h" }

$dest = Join-Path ([Environment]::GetFolderPath("Desktop")) "vcc-doctor-report.txt"
$out | Set-Content -Path $dest -Encoding UTF8
Write-Host ""; Write-Host "Saved to $dest"
