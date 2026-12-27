# Прави publish\handy-db_<версия>_amd64.deb. Нужни са .NET SDK и Docker.
# Версията е от датата и часа, за да се приема всеки нов пакет като обновяване.
param([string]$Version = (Get-Date -Format 'yyyy.MM.dd.HHmm'))
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path "$PSScriptRoot\..\..").Path
$work = "$project\src\obj\deb"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
dotnet publish "$project\src\HandyDb.csproj" -p:PublishProfile=linux-x64
if ($LASTEXITCODE) { exit $LASTEXITCODE }
docker run --rm -v "${work}:/work" -v "${PSScriptRoot}:/files:ro" -v "${project}:/project:ro" debian:13 `
    sh -c "tr -d '\r' < /files/build-deb.sh | sh -s $Version"
if ($LASTEXITCODE) { exit $LASTEXITCODE }
New-Item -ItemType Directory -Force "$project\publish" | Out-Null
Move-Item "$work\handy-db_${Version}_amd64.deb" "$project\publish" -Force
Remove-Item $work -Recurse -Force
Get-Item "$project\publish\handy-db_${Version}_amd64.deb"
