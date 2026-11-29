# Deploy the code built by package.ps1 to the stack in infra/terraform (functions, site, CDN refresh).
# Terraform creates the resources; this only replaces code and files. CI runs it on every push to main.
#   ./scripts/package.ps1; ./scripts/deploy.ps1
# Without arguments the names come from Terraform outputs; CI, which has no state access, passes them.
param(
    [string]$WebBucket,
    [string]$DistributionId,
    [string]$FunctionPrefix = "job-market-radar",
    [string]$Region = "ap-southeast-1"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "artifacts"
$tf = Join-Path $root "infra/terraform"
if (-not $WebBucket) { $WebBucket = terraform "-chdir=$tf" output -raw web_bucket }
if (-not $DistributionId) { $DistributionId = terraform "-chdir=$tf" output -raw distribution_id }

# aws is called directly, never through @args: on Linux pwsh expands "*" in splatted arguments into file
# names, which turned --exclude "*" into "docs infra scripts src tests" (CI run 46146420225).
function Assert-Aws([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "aws $step failed (exit $LASTEXITCODE)" }
}

foreach ($f in @(@{ name = "$FunctionPrefix-api"; zip = "api.zip" },
                 @{ name = "$FunctionPrefix-cv"; zip = "api.zip" },   # same package, Radar__Mode=cv
                 @{ name = "$FunctionPrefix-export"; zip = "loader.zip" },
                 @{ name = "$FunctionPrefix-load"; zip = "loader.zip" })) {
    aws lambda update-function-code --region $Region --function-name $f.name `
        --zip-file "fileb://$(Join-Path $out $f.zip)" --query "LastUpdateStatus" --output text | Out-Null
    Assert-Aws "lambda update-function-code $($f.name)"
    aws lambda wait function-updated-v2 --region $Region --function-name $f.name
    Assert-Aws "lambda wait $($f.name)"
    "updated $($f.name)"
}

# The site, in an order that never leaves index.html pointing at a file that is not there yet:
# .wasm first (needs its own type for streaming compilation), then the other assets, index.html last.
# Precompressed copies are not uploaded (CloudFront compresses). Nothing is deleted: the file names are
# fingerprinted, and a browser or edge still holding the previous index.html keeps loading the old ones.
$site = Join-Path $out "web/wwwroot"
aws s3 sync $site "s3://$WebBucket" --exclude "*" --include "*.wasm" --content-type "application/wasm" --only-show-errors
Assert-Aws "s3 sync (wasm)"
aws s3 sync $site "s3://$WebBucket" --exclude "*.br" --exclude "*.gz" --exclude "*.wasm" --exclude "index.html" `
    --exclude "appsettings.Development.json" --only-show-errors
Assert-Aws "s3 sync (assets)"
aws s3 cp (Join-Path $site "index.html") "s3://$WebBucket/index.html" --cache-control "no-cache" --only-show-errors
Assert-Aws "s3 cp index.html"
aws cloudfront create-invalidation --distribution-id $DistributionId --paths "/*" --query "Invalidation.Id" --output text
Assert-Aws "cloudfront create-invalidation"
"site uploaded"
