# Build what gets deployed: two Lambda zips (the API, used by the api and cv functions, and the Loader, used by
# export and load) and the static site. Output in artifacts/ (not committed).
#   ./scripts/package.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "artifacts"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $out | Out-Null

function Publish-Function([string]$project, [string]$name, [string[]]$extra = @()) {
    $dir = Join-Path $out $name
    # Framework-dependent: the dotnet10 Lambda runtime provides .NET and ASP.NET Core.
    dotnet publish (Join-Path $root "src/$project") -c Release -r linux-arm64 --self-contained false `
        -p:GenerateDocumentationFile=false -o $dir --nologo -v q $extra
    if ($LASTEXITCODE -ne 0) { throw "publish $project failed" }
    Get-ChildItem $dir -Recurse -Include *.pdb | Remove-Item
    $zip = Join-Path $out "$name.zip"
    Compress-Archive -Path (Join-Path $dir "*") -DestinationPath $zip
    "{0,-12} {1,6:N1} MB zipped" -f "$name.zip", ((Get-Item $zip).Length / 1MB)
}

# The API answers people, so it is compiled ahead of time (ReadyToRun): less than half the CPU to the first answer.
Publish-Function "Radar.Api" "api" @("-p:PublishReadyToRun=true")
Publish-Function "Radar.Loader" "loader"

dotnet publish (Join-Path $root "src/Radar.Web") -c Release -o (Join-Path $out "web") --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "publish Radar.Web failed" }
$site = Join-Path $out "web/wwwroot"
"{0,-12} {1,6:N1} MB (uncompressed files; CloudFront compresses on the way out)" -f "site", `
    ((Get-ChildItem $site -Recurse -File -Exclude *.br, *.gz | Measure-Object Length -Sum).Sum / 1MB)
