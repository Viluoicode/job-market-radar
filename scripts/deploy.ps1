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

function Invoke-Aws {
    aws @args
    if ($LASTEXITCODE -ne 0) { throw "aws $($args[0]) $($args[1]) failed" }
}

foreach ($f in @(@{ name = "$FunctionPrefix-api"; zip = "api.zip" },
                 @{ name = "$FunctionPrefix-export"; zip = "loader.zip" },
                 @{ name = "$FunctionPrefix-load"; zip = "loader.zip" })) {
    Invoke-Aws lambda update-function-code --region $Region --function-name $f.name `
        --zip-file "fileb://$(Join-Path $out $f.zip)" --query "LastUpdateStatus" --output text | Out-Null
    Invoke-Aws lambda wait function-updated-v2 --region $Region --function-name $f.name
    "updated $($f.name)"
}

# The site: precompressed copies are not uploaded (CloudFront compresses). .wasm needs its own type for
# streaming compilation; everything else gets its type from the extension.
$site = Join-Path $out "web/wwwroot"
Invoke-Aws s3 sync $site "s3://$WebBucket" --delete --exclude "*.br" --exclude "*.gz" --exclude "*.wasm" --only-show-errors
Invoke-Aws s3 sync $site "s3://$WebBucket" --exclude "*" --include "*.wasm" --content-type "application/wasm" --only-show-errors
Invoke-Aws cloudfront create-invalidation --distribution-id $DistributionId --paths "/*" --query "Invalidation.Id" --output text
"site uploaded"
