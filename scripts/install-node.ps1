# Install or update a ZP node on Windows with Docker Desktop:
#
#   irm https://navora.network/install-node.ps1 | iex          or, in the unpacked source:  powershell -ExecutionPolicy Bypass -File scripts\install-node.ps1
#
# What it does: checks the disk, the ports and Docker, downloads this version's source and checks its sha256 (the published copy of this
# script; from the unpacked source it uses that source), builds the node image from it, and starts the node, which syncs from genesis
# and checks every block. Run it again to update; the settings and the chain are kept.
# Options, set before the command: $env:SNAPSHOT=1 (start from a chain snapshot: faster, its balances and contract states are trusted,
# Docker/README.md), $env:WALLET_API=0 (no address index, no access for a wallet page), $env:MINER_THREADS=2.
# Not published yet: not tried on a real Windows computer.
# Plain ASCII, for Windows PowerShell 5.1. No "exit": with iex it would close the window.
function Install-ZpNode {
  $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
  $Version = "$env:ZP_VERSION"; $Sha256 = "$env:ZP_SHA256"   # filled in the published copy by scripts/make-release.sh
  $Url = if ($env:ZP_URL) { $env:ZP_URL } else { "https://navora.network/download/zen-node-$Version.tar.gz" }
  $Tar = Join-Path $env:SystemRoot 'System32\tar.exe'
  function Run([string] $What, [scriptblock] $Command) { & $Command; if ($LASTEXITCODE -ne 0) { throw "$What failed (exit $LASTEXITCODE)." } }

  if ($Sha256) { $Dir = Join-Path $env:USERPROFILE 'zp-node' } else { $Dir = Split-Path -Parent $PSScriptRoot }
  if (-not $Sha256 -and -not (Test-Path (Join-Path $Dir 'Docker\Dockerfile.net10'))) { throw 'Run this from the unpacked source.' }
  $EnvFile = Join-Path $Dir '.env'; $First = -not (Test-Path $EnvFile)

  Write-Host '== Checks'
  if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { throw 'This needs an Intel or AMD processor; this computer has an ARM one.' }
  if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Install Docker Desktop and open it, then run this again: https://www.docker.com/products/docker-desktop/' }
  cmd /c 'docker info >nul 2>&1'; if ($LASTEXITCODE -ne 0) { throw 'Docker is not running. Open Docker Desktop, wait until it says it is running, then run this again.' }
  if ($First) {
    $Need = if ($env:SNAPSHOT -eq '1') { 30 } else { 25 }
    $Free = [math]::Floor((Get-PSDrive -Name $env:USERPROFILE.Substring(0, 1)).Free / 1GB); Write-Host "free disk: $Free GB (needs $Need)"
    if ($Free -lt $Need) { throw 'Not enough free disk.' }
    foreach ($Port in 9655, 11567) {
      $Client = New-Object Net.Sockets.TcpClient
      try { $Client.Connect('127.0.0.1', $Port); $Used = $true } catch { $Used = $false } finally { $Client.Close() }
      if ($Used) { throw "Port $Port is in use: is another ZP node running? Stop it first." }
    }
  }

  if ($Sha256 -and (Test-Path $Dir) -and (Get-ChildItem -Force $Dir) -and -not (Test-Path (Join-Path $Dir 'Docker\Dockerfile.net10'))) {
    throw "$Dir is not empty and is not a ZP node's folder. Nothing was changed. Rename or move that folder, then run this again."
  }
  if ($Sha256) {
    Write-Host "== Download zen-node $Version"
    New-Item -ItemType Directory -Force $Dir | Out-Null
    $Temp = Join-Path $Dir '.download'; if (Test-Path $Temp) { Remove-Item -Recurse -Force $Temp }; New-Item -ItemType Directory $Temp | Out-Null
    $File = Join-Path $Temp 'src.tar.gz'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $File
    if ((Get-FileHash -Algorithm SHA256 $File).Hash -ne $Sha256) { Remove-Item -Recurse -Force $Temp; throw 'The download does not match its sha256. Nothing was changed.' }
    Run 'Unpacking' { & $Tar -xzf $File -C $Temp }
    # the new source in place of the old one; the settings (.env) stay, and the chain is in a Docker volume
    Get-ChildItem -Force $Dir | Where-Object { $_.Name -notin '.env', '.download', 'zen-data' } | Remove-Item -Recurse -Force
    Get-ChildItem -Force (Join-Path $Temp "zen-node-$Version") | Move-Item -Destination $Dir
    Remove-Item -Recurse -Force $Temp
  }

  Push-Location $Dir
  try {
    $Use = '.env'
    if ($First) {
      $Use = '.env.new'
      $Threads = if ($env:MINER_THREADS) { $env:MINER_THREADS } else { '0' }; $Wallet = if ($env:WALLET_API) { $env:WALLET_API } else { '1' }
      # a Windows folder is about 4 times slower for the database than a Docker volume
      $Lines = @("MINER_THREADS=$Threads", 'PUBLIC_NODE=0', "WALLET_API=$Wallet", 'ZEN_DATA=zen-data'); if ([Environment]::ProcessorCount -ge 4) { $Lines += 'ZEN_CPUS=2.0' }
      [IO.File]::WriteAllText((Join-Path $Dir '.env.new'), ($Lines -join "`n") + "`n")
    }
    Write-Host '== Building the node from its source (10-20 minutes the first time)'
    Run 'The build' { docker compose --env-file $Use build }
    if ($First -and $env:SNAPSHOT -eq '1') {
      Write-Host '== Chain snapshot (about 5 GB; only one whose sha256 is listed in Docker/snapshots.sha256)'
      $null | docker compose --env-file $Use run --rm --no-deps -T --entrypoint /load-snapshot.sh zen-node
      if ($LASTEXITCODE -ne 0) { throw 'the snapshot could not be loaded. Run the same command again, or run $env:SNAPSHOT=0 first to check the whole chain instead (a few hours).' }
    }
    if ($First) { Move-Item -Force '.env.new' '.env' }   # only now: an install that stopped halfway starts over as a first one
    Write-Host '== Start'
    Run 'The start' { docker compose up -d }
  } finally { Pop-Location }

  $Info = $null
  for ($i = 0; $i -lt 60 -and -not $Info; $i++) { try { $Info = Invoke-RestMethod -TimeoutSec 5 'http://127.0.0.1:11567/blockchain/info' } catch { Start-Sleep 5 } }
  if ($Info) { Write-Host "block $($Info.blocks) of $($Info.headers)" } else { Write-Host 'It is still starting.' }
  Write-Host ''
  Write-Host "Your ZP node runs from $Dir and starts again with Docker Desktop."
  Write-Host '  Status:  irm http://127.0.0.1:11567/blockchain/info   (synced when blocks equals headers and initialBlockDownload is False)'
  Write-Host '  Log, stop, start:  Docker Desktop, Containers, zen-node'
  Write-Host '  Update:  run the install command again'
}
try { Install-ZpNode } catch { Write-Host "The node was not installed: $($_.Exception.Message)" -ForegroundColor Red }
