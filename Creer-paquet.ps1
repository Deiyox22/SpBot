# Builds the installer to give to someone else: dist\Installer-SpBot.exe (and the same file under its old name, Installer-A2B.exe,
# which an installed A2B downloads to update itself: it then becomes SpBot).
# Self-contained programs (nothing to install), the game data shared by everyone, and none of your own files
# (logs, captures, history and settings of your characters). Only files named here go in.
#   .\Creer-paquet.ps1            builds only
#   .\Creer-paquet.ps1 -Publier   builds, then puts it on GitHub: every friend's app takes it
param([switch]$Publier)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$repo = 'Deiyox22/A2B'

# The release name (v2026.12.20, then v2026.12.20.2 ...), written in engine\version.txt: an installed SpBot compares it with the latest
# release on GitHub (app\shared\Updater.cs). Without -Publier: just before today's releases, so the next release is taken.
$tag = 'v' + (Get-Date).AddDays(-1).ToString('yyyy.MM.dd') + '.999'
if ($Publier) {
    $ErrorActionPreference = 'Continue'
    $tag = 'v' + (Get-Date -Format 'yyyy.MM.dd')
    $n = 1
    while ((gh release view $tag --repo $repo 2>$null) -and $LASTEXITCODE -eq 0) { $n++; $tag = 'v' + (Get-Date -Format 'yyyy.MM.dd') + ".$n" }
    $ErrorActionPreference = 'Stop'
}

$dist = Join-Path $root 'dist'
$out = Join-Path $dist 'SpBot'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force "$out\web", "$out\engine\relay", "$out\engine\data\servers", "$out\engine\logs", "$out\engine\ui" | Out-Null

# The relay and the app share no project: published at the same time.
$jobs = foreach ($one in @('relay', "$root\engine\src\A2B.Relay"), @('app', "$root\app")) {
    Start-Job -Name $one[0] -ArgumentList $one[1], "$dist\build-$($one[0])" -ScriptBlock {
        param($project, $to)
        dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:NuGetAudit=false -v q --nologo -o $to
        if ($LASTEXITCODE) { throw "publication : $project" }
    }
}
$jobs | Wait-Job | Receive-Job
$jobs | Remove-Job
Copy-Item "$dist\build-relay\A2B.Relay.exe" "$out\engine\relay\"
Copy-Item "$dist\build-app\*" $out -Recurse -Exclude '*.pdb'
Remove-Item "$dist\build-relay", "$dist\build-app" -Recurse -Force

# The page, by name: web\ also holds the site's deployment settings (.env.local, .vercel), which stay here.
foreach ($file in 'index.html', 'spbot.css', 'config.js', 'local.js', 'sw.js', 'manifest.webmanifest', 'patch-notes.json') { Copy-Item "$root\web\$file" "$out\web\" }
Copy-Item "$root\web\*.png", "$root\web\*.jpg" "$out\web\"

# Shared data only: the game's tables and what the bot learned about maps and monsters (A2B's copy until SpBot took it at its first start).
$data = Join-Path $root 'engine\data'
if (-not (Test-Path "$data\alea-protocol.json")) { $data = Join-Path (Split-Path $root) 'A2B\data' }
foreach ($pattern in 'alea-*.json', 'alea-readers.js', 'boss-mechanics.json', 'boss-rules-auto.json', 'calibration.json', 'exit-doors.json', 'ground.json', 'harvest-learned.json', 'learned.json', 'map-links.json', 'monster-rules.json', 'monster-traits.json') {
    Copy-Item "$data\$pattern" "$out\engine\data\" -ErrorAction SilentlyContinue
}
Copy-Item "$data\servers\*" "$out\engine\data\servers\" -ErrorAction SilentlyContinue
foreach ($game in 'zia', 'multizia') {
    New-Item -ItemType Directory -Force "$out\engine\data\$game" | Out-Null
    foreach ($pattern in 'alea-*.json', 'zia-maps.json', 'boss-mechanics.json', 'boss-rules-auto.json', 'monster-rules.json', 'monster-traits.json', 'unknown-spells.json') { Copy-Item "$data\$game\$pattern" "$out\engine\data\$game\" }
    foreach ($pattern in 'npc-dungeon-guide.json', 'npc-dungeons.json', 'npc-maps.json', 'monster-hits.json') { Copy-Item "$data\$game\$pattern" "$out\engine\data\$game\" -ErrorAction SilentlyContinue }
}
Remove-Item "$out\engine\data\alea-schema.old.json" -ErrorAction SilentlyContinue
if (-not (Test-Path "$out\engine\data\alea-protocol.json")) { throw 'donnees du jeu introuvables' }
Copy-Item "$root\engine\ui\index.html", "$root\engine\ui\patch-notes.json" "$out\engine\ui\"
Copy-Item "$root\setup\LISEZ-MOI.txt", "$root\setup\Jouer-sans-bot.bat" $out
Set-Content "$out\engine\version.txt" $tag -Encoding ASCII

$note = (Get-Content "$root\web\patch-notes.json" -Raw -Encoding UTF8 | ConvertFrom-Json)[0]
if ($Publier -and -not $note.id.StartsWith((Get-Date -Format 'yyyy-MM-dd'))) { Write-Warning ('web\patch-notes.json : la note la plus recente date du ' + $note.id + '. Ajoute une note pour cette version.') }

# Nothing personal may leave this PC: the package is refused if one of these slipped in.
$private = Get-ChildItem $out -Recurse -File -Force | Where-Object { $_.Name -match '^(\.env|cloud|bot-settings|history\.|companions|damage-samples|fight-records|recording|app-settings|known-zaaps|outcomes)|\.(log|jsonl)$' }
if ($private) { throw ('fichiers personnels dans le paquet : ' + ($private.FullName -join ', ')) }

$zip = Join-Path $dist 'SpBot.zip'
if (Test-Path $zip) { Remove-Item $zip }
# tar (in Windows) writes a zip with / in the paths, which every unzip tool reads.
Push-Location $dist
& (Join-Path $env:SystemRoot 'System32\tar.exe') -a -c -f SpBot.zip SpBot
Pop-Location
if ($LASTEXITCODE) { throw 'zip' }

dotnet publish "$root\setup" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:NuGetAudit=false "-p:Payload=$zip" -v q --nologo -o "$dist\build-setup"
if ($LASTEXITCODE) { throw "publication de l'installateur" }
Copy-Item "$dist\build-setup\Installer-SpBot.exe" $dist -Force
Copy-Item "$dist\build-setup\Installer-SpBot.exe" "$dist\Installer-A2B.exe" -Force
Remove-Item "$dist\build-setup" -Recurse -Force
"Installateur pret ($tag) : $dist\Installer-SpBot.exe (" + [math]::Round((Get-Item "$dist\Installer-SpBot.exe").Length / 1MB) + ' Mo)'

if ($Publier) {
    $ErrorActionPreference = 'Continue'
    # Every version is scanned by Windows Defender before it goes out (the site's /securite page says so): a threat stops the publication.
    & "$env:ProgramFiles\Windows Defender\MpCmdRun.exe" -Scan -ScanType 3 -File "$dist\Installer-SpBot.exe" -DisableRemediation | Out-Null
    if ($LASTEXITCODE) { throw 'Windows Defender a trouve une menace dans l''installateur (ou n''a pas pu l''analyser) : rien n''est publie.' }
    'Windows Defender : aucune menace.'
    gh release create $tag "$dist\Installer-SpBot.exe" "$dist\Installer-A2B.exe" --repo $repo --title ('SpBot du ' + (Get-Date -Format 'dd/MM/yyyy HH:mm')) --notes 'SpBot remplace A2B. L''app propose cette mise a jour toute seule au lancement. Sinon, lance Installer-SpBot.exe : tes personnages et tes reglages sont gardes.'
    if ($LASTEXITCODE) { throw 'publication sur GitHub' }
    "Publie : https://github.com/$repo/releases/latest/download/Installer-SpBot.exe"
}
