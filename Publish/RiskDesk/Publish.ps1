# Builds the risk-desk packages, one per folder in Templates (Adrian, NewRelease, THREADRIPPER, ...): the Remote Mirror and the Workspace as
# standalone exes for any x64 Windows PC, with Start.bat, the template's files (its two configs and its Data folder: the server's folder
# and default layouts) and the short guide beside them, into Staging\BigajRiskDesk_<template> beside this script, each zipped to
# Staging\BigajRiskDesk_<template>.zip (see Spec.md "Risk desk package"), and the phone app every phone installs, Staging\HFT.apk (see
# Spec.md "The phone"). Every build carries one build number: -BuildNumber (the box deploy passes the box's), else Unix time in minutes.
# Sends nothing anywhere, unless -Release: then the APK and the two exes become release build-<number> in two GitHub repos, which older
# desks and phones update to (see Spec.md "Self-update"). Run from anywhere: .\Publish\RiskDesk\Publish.ps1 [-BuildNumber <number>] [-Release]
param ([long]$BuildNumber = [Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 60), [switch]$Release)
$ErrorActionPreference = 'Stop'
$solutionDirectory = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$stageDirectory = Join-Path $PSScriptRoot 'Staging'
$buildDirectory = Join-Path $stageDirectory 'Build'   # the exes, built once and copied into every package
$templateDirectories = Get-ChildItem (Join-Path $PSScriptRoot 'Templates') -Directory   # each: MirrorConfig.json, WorkspaceConfig.json, Data\

# Step 1: an empty build folder, so nothing from an earlier build ships
if (Test-Path $buildDirectory) { Remove-Item -Recurse -Force $buildDirectory }
New-Item -ItemType Directory -Force $buildDirectory | Out-Null

# Step 2: both programs for AVX2, with the build number, one build node (in parallel two builds of one shared project collide on its obj
# files), not kept after (a kept node's Avalonia XAML compiler holds Widget's and Provider's Release dll and pdb open, so the next build
# cannot write them). Why AVX2: the box's own build is x86-64-v4 (AVX-512), which stops with an illegal instruction on most desk PCs
foreach ($projectName in 'Mirror', 'Workspace') {
    dotnet publish (Join-Path $solutionDirectory "$projectName\$projectName.csproj") -c Release -r win-x64 -p:IlcInstructionSet=x86-64-v3 -p:HftBuildNumber=$BuildNumber -m:1 -nodeReuse:false -o $buildDirectory
    if ($LASTEXITCODE -ne 0) { throw "Publish.ps1: dotnet publish $projectName failed with exit code $LASTEXITCODE; see the output above" }
}

# Step 3: debug symbols, the JSON generator and the libraries' runtime files stay behind
Remove-Item (Join-Path $buildDirectory '*.pdb'), (Join-Path $buildDirectory '*.dbg'), (Join-Path $buildDirectory 'Generator.*'), (Join-Path $buildDirectory '*.runtimeconfig.json'), (Join-Path $buildDirectory '*.deps.json')

# Step 4: the short guide, minus its owner-check comment, with only the screenshots it shows; the detailed guide stays behind
$guideSourceDirectory = Join-Path $PSScriptRoot 'Guide'
$guideHtml = [System.IO.File]::ReadAllText((Join-Path $guideSourceDirectory 'RiskDeskGuide.html'))
$guideImagePaths = [regex]::Matches($guideHtml, 'images/[^"]+\.png') | ForEach-Object { $_.Value } | Sort-Object -Unique

foreach ($templateDirectory in $templateDirectories) {
    # Step 5: an empty package folder per template, named so its zip unzips to BigajRiskDesk_<template>
    $packageDirectory = Join-Path $stageDirectory "BigajRiskDesk_$($templateDirectory.Name)"
    $zipPath = "$packageDirectory.zip"
    if (Test-Path $packageDirectory) { Remove-Item -Recurse -Force $packageDirectory }
    New-Item -ItemType Directory -Force $packageDirectory | Out-Null

    # Step 6: the exes, the launcher, the template's configs and Data folder, and the guide
    Copy-Item (Join-Path $buildDirectory '*') $packageDirectory -Recurse
    Copy-Item (Join-Path $PSScriptRoot 'Start.bat') $packageDirectory
    Copy-Item (Join-Path $templateDirectory.FullName '*') $packageDirectory -Recurse
    New-Item -ItemType Directory -Force (Join-Path $packageDirectory 'images') | Out-Null
    foreach ($imagePath in $guideImagePaths) {
        Copy-Item (Join-Path $guideSourceDirectory $imagePath) (Join-Path $packageDirectory $imagePath)
    }
    [System.IO.File]::WriteAllText((Join-Path $packageDirectory 'RiskDeskGuide.html'), ($guideHtml -replace '(?s)<!--\s*OWNER CHECK.*?-->\s*', ''))

    # Step 7: the zip to hand out
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Compress-Archive -Path $packageDirectory -DestinationPath $zipPath
    Write-Host "Publish.ps1: $zipPath"
}

# Step 8: the phone app once, with its config (Phone\MirrorConfig.json: every phone dials the Threadripper's relay) and the build number,
# which is also its version code. Why this PC's debug key, which a Release build signs with by default: a phone installs a newer APK
# over the old one only under the same key. One build node, not kept, as in Step 2
$phonePublishDirectory = Join-Path $stageDirectory 'Phone'
$apkPath = Join-Path $stageDirectory 'HFT.apk'
dotnet publish (Join-Path $solutionDirectory 'Phone\Phone.csproj') -f net10.0-android -c Release -m:1 -nodeReuse:false -o $phonePublishDirectory -p:JavaSdkDirectory="$env:LOCALAPPDATA\Android\Jdk" -p:AndroidSdkDirectory="$env:LOCALAPPDATA\Android\Sdk" -p:HftBuildNumber=$BuildNumber
if ($LASTEXITCODE -ne 0) { throw "Publish.ps1: dotnet publish Phone failed with exit code $LASTEXITCODE; see the output above" }
Copy-Item (Join-Path $phonePublishDirectory 'com.bigaj.hft-Signed.apk') $apkPath -Force
Write-Host "Publish.ps1: $apkPath, build $BuildNumber"

# Step 9 (-Release only): the APK and the two exes as release build-<number>, tagged at each repo's main; the notes name the commit built
# here, since a deploy may run before its commit is pushed. Why two repos: builds up to 29977349 still ask HFT_csharp, so the build that moves
# them to HFT_releases has to be there too. One that has the release is passed over, so a run that failed halfway can be repeated
if ($Release) {
    $commitHash = git -C $solutionDirectory rev-parse HEAD
    $uncommittedNote = if (git -C $solutionDirectory status --porcelain) { ' plus uncommitted changes' } else { '' }
    foreach ($repositoryName in 'HFT_releases', 'HFT_csharp') {
        $releaseTags = gh release list --repo "emilbigaj/$repositoryName" --limit 1000 --json tagName --jq '.[].tagName'
        if ($LASTEXITCODE -ne 0) { throw "Publish.ps1: gh release list of $repositoryName failed with exit code $LASTEXITCODE; see the output above (needs the GitHub CLI, signed in: winget install GitHub.cli, then gh auth login)" }
        if ($releaseTags -contains "build-$BuildNumber") {
            Write-Host "Publish.ps1: $repositoryName already has build $BuildNumber"
            continue
        }
        gh release create "build-$BuildNumber" $apkPath (Join-Path $buildDirectory 'Mirror.exe') (Join-Path $buildDirectory 'Workspace.exe') --repo "emilbigaj/$repositoryName" --target main --title "Build $BuildNumber" --notes "Built from local commit $commitHash$uncommittedNote."
        if ($LASTEXITCODE -ne 0) { throw "Publish.ps1: gh release create in $repositoryName failed with exit code $LASTEXITCODE; see the output above" }
        Write-Host "Publish.ps1: released build $BuildNumber in $repositoryName"
    }
}
