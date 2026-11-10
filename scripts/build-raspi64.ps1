param(
    [string]$ImageTag = "raspi64"
)

$ErrorActionPreference = "Stop"

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$artifactDirectory = Join-Path $repositoryRoot "artifacts/raspi64"
$apiImage = "weatherapp-api:$ImageTag"
$clientImage = "weatherapp-client:$ImageTag"
$imageArchive = Join-Path $artifactDirectory "weatherapp-$ImageTag.tar"

function Invoke-Docker {
    param([string[]]$Arguments)

    & docker @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "docker $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

Push-Location $repositoryRoot
try {
    Invoke-Docker @("buildx", "inspect", "--bootstrap")
    New-Item -ItemType Directory -Path $artifactDirectory -Force | Out-Null

    Invoke-Docker @(
        "buildx", "build", "--platform", "linux/arm64", "--load",
        "--tag", $apiImage,
        "--file", "src/WeatherApi/Dockerfile",
        "."
    )

    Invoke-Docker @(
        "buildx", "build", "--platform", "linux/arm64", "--load",
        "--tag", $clientImage,
        "--file", "src/WeatherApp.Client/Dockerfile.production",
        "."
    )

    Invoke-Docker @("save", "--output", $imageArchive, $apiImage, $clientImage)
    $composeContent = Get-Content "docker-compose.raspi.yml" -Raw
    $composeContent = $composeContent.Replace("weatherapp-api:raspi64", $apiImage)
    $composeContent = $composeContent.Replace("weatherapp-client:raspi64", $clientImage)
    Set-Content (Join-Path $artifactDirectory "docker-compose.raspi.yml") $composeContent -Encoding utf8

    Write-Host "Built linux/arm64 images:"
    Write-Host "  $apiImage"
    Write-Host "  $clientImage"
    Write-Host "Transfer this archive and docker-compose.raspi.yml to the Raspberry Pi:"
    Write-Host "  $imageArchive"
    Write-Host "On the Pi, run: docker load --input weatherapp-$ImageTag.tar"
    Write-Host "Then run: docker compose -f docker-compose.raspi.yml up -d"
} finally {
    Pop-Location
}
