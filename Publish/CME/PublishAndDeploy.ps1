param (
	[string]$SolutionDir = "",
	[string]$SolutionName = ""
)

# 1. Fallback logic: If VS passes empty strings, use the solution this script sits in (Publish\CME\ is two levels below it)
if ([string]::IsNullOrWhiteSpace($SolutionDir) -or $SolutionDir -eq '""' -or $SolutionDir -eq '"\"')
{
	$SolutionDir = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
}

# The build lands beside this script; relative, because the WSL commands below run from $SolutionDir
[string]$stageDirectory = "./Publish/CME/Staging"

if ([string]::IsNullOrWhiteSpace($SolutionName) -or $SolutionName -eq '""') 
{
	$SolutionName = (Get-Item $SolutionDir).Name
}

Clear-Host
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "    Deploying $SolutionName to CME Server (AOT)" -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host ""

# 2. Prompt for the commit comment
[string]$comment = Read-Host "Enter Comment for Snapshot"

if ([string]::IsNullOrWhiteSpace($comment)) 
{
	Write-Host "`nDeployment cancelled: Comment is required." -ForegroundColor Red
	Write-Host ""
	Read-Host "Press Enter to exit"
	exit
}

# Format the comment and folder names
[string]$safeComment = $comment -replace '[^a-zA-Z0-9\-_]', '_'
[string]$dateStr = Get-Date -Format "yyyy-MM-dd_HH-mm-ss"

# Define the new directory structure
[string]$remoteBase = "~/csharp/$SolutionName"
[string]$remoteActive = "$remoteBase/$SolutionName"
[string]$remoteArchive = "$remoteBase/${SolutionName}_${dateStr}_${safeComment}"

# Navigate to the project directory
Set-Location -Path $SolutionDir

# 3. A strategy solution's source, committed before the build, so the commit is what was built; step 7 pushes it to its private GitHub
# repo (see Spec.md "Strategy source on GitHub"). HFT itself, the one solution with a desk package, is never committed here
[string]$deskPublishScript = Join-Path $SolutionDir 'Publish\RiskDesk\Publish.ps1'
[bool]$isStrategySourceKept = (Test-Path (Join-Path $SolutionDir '.git')) -and -not (Test-Path $deskPublishScript)
if ($isStrategySourceKept)
{
	git add -A
	if (git status --porcelain) { git commit -q -m $safeComment }
	if ($LASTEXITCODE -ne 0)
	{
		Write-Host "`n[ERROR] The source could not be committed (see above). Deployment aborted." -ForegroundColor Red
		Read-Host "Press Enter to close this window"
		exit
	}
}

# 4. Build Release Payload (Native AOT via WSL)
# The box, the desks and the phones carry this one number: an older desk or phone that connects takes the release of it (see Spec.md "Self-update")
[long]$buildNumber = [Math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 60)
Write-Host "`n[1/4] Building $SolutionName build $buildNumber (Release - Native AOT via WSL)..." -ForegroundColor Yellow

# Output directory: Publish/CME/Staging (was ./deploy_stage until 2026-10-16)
wsl dotnet publish -c Release -r linux-x64 -o $stageDirectory /p:WSL_BUILD=true /p:CleanOnPublish=true /p:HftBuildNumber=$buildNumber

if ($LASTEXITCODE -ne 0) 
{
	Write-Host "`n[ERROR] Release build failed! Deployment aborted." -ForegroundColor Red
	Read-Host "Press Enter to close this window"
	exit
}

# 5. Sync to CME Server via WSL rsync
[string]$wslKeyPath = "~/.ssh/bigaj"
[string]$remoteHost = "bigaj@cme"   # the CME box over Tailscale (MagicDNS); its 10.172.13.228 address is not reachable from here
[string]$remoteTarget = "${remoteHost}:$remoteActive/"

Write-Host "`n[2/4] Syncing to CME Server ($remoteTarget)..." -ForegroundColor Yellow

# Ensure remote active directory exists
ssh -i C:\Home\ssh\bigaj $remoteHost "mkdir -p $remoteActive"

# Sync using WSL. 
# Added --exclude to ignore intermediate files.
# Added -m (--prune-empty-dirs) to prevent empty project folders from syncing.
wsl rsync -avzPm --delete --exclude='bin/' --exclude='obj/' -e "ssh -i $wslKeyPath -o StrictHostKeyChecking=no" "$stageDirectory/" $remoteTarget
if ($LASTEXITCODE -ne 0) 
{
	Write-Host "`n[ERROR] rsync failed! The deployment did not reach the server." -ForegroundColor Red
	Read-Host "Press Enter to close this window"
	exit
}

# 6. Create the History Snapshot
Write-Host "`n[3/4] Creating history snapshot on CME server..." -ForegroundColor Yellow
ssh -i C:\Home\ssh\bigaj $remoteHost "cp -a $remoteActive $remoteArchive"

if ($LASTEXITCODE -ne 0) 
{
	Write-Host "`n[ERROR] Failed to create the history snapshot on the remote server." -ForegroundColor Red
	Read-Host "Press Enter to close this window"
	exit
}

# 7. On GitHub, only once the box has the build: HFT's exes and app as release build-<number> in HFT_releases and HFT_csharp, for desks and phones (the
# box never talks to GitHub); a strategy's source to its own private repo, tagged build-<number>
if (Test-Path $deskPublishScript)
{
	Write-Host "`n[4/4] Publishing build $buildNumber for desks and phones..." -ForegroundColor Yellow
	try
	{
		& $deskPublishScript -BuildNumber $buildNumber -Release
	}
	catch
	{
		# Why not abort: the box is deployed; only the release is missing, and it can be published again on its own
		Write-Host "`n[ERROR] The box is deployed, but release build-$buildNumber was not published: $($_.Exception.Message)" -ForegroundColor Red
		Write-Host "Publish it with: .\Publish\RiskDesk\Publish.ps1 -BuildNumber $buildNumber -Release" -ForegroundColor Red
	}
}

if ($isStrategySourceKept)
{
	Write-Host "`n[4/4] Pushing the source of build $buildNumber to its private GitHub repo..." -ForegroundColor Yellow
	git tag "build-$buildNumber"
	# Why ask every time: a repo made public by mistake must never receive strategy code
	[string]$repoVisibility = gh repo view (git remote get-url origin) --json visibility --jq .visibility
	if ($repoVisibility -eq 'PRIVATE') { git push -q origin main "build-$buildNumber" }
	if ($repoVisibility -ne 'PRIVATE' -or $LASTEXITCODE -ne 0)
	{
		Write-Host "`n[ERROR] The box is deployed, but its source was not pushed: the repo is '$repoVisibility', must be PRIVATE, and gh must be signed in (gh auth login)." -ForegroundColor Red
		Write-Host "Once that is right, push it from $SolutionDir with: git push origin main build-$buildNumber" -ForegroundColor Red
	}
}

Write-Host "`n=====================================================" -ForegroundColor Green
Write-Host "  Deployment Complete (Release AOT only)!" -ForegroundColor Green
Write-Host "=====================================================" -ForegroundColor Green
Write-Host "Active version   : $remoteActive/" -ForegroundColor DarkGray
Write-Host "History snapshot : $remoteArchive" -ForegroundColor DarkGray
Write-Host "Build number     : $buildNumber" -ForegroundColor DarkGray
Write-Host ""

# Keep the window open until you press Enter
Read-Host "Press Enter to close this window"
