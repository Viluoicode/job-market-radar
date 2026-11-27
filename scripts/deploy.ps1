# Deploy the code built by package.ps1 to the stack in infra/terraform (functions, site, CDN refresh).
# Terraform creates the resources; this only replaces code and files. CI runs the same steps on main.
#   ./scripts/package.ps1; ./scripts/deploy.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "artifacts"
$tf = Join-Path $root "infra/terraform"

$functions = terraform "-chdir=$tf" output -json function_names | ConvertFrom-Json
$bucket = terraform "-chdir=$tf" output -raw web_bucket
$distribution = terraform "-chdir=$tf" output -raw distribution_id
$region = "ap-southeast-1"

foreach ($f in @(@{ name = $functions.api; zip = "api.zip" },
                 @{ name = $functions.export; zip = "loader.zip" },
                 @{ name = $functions.load; zip = "loader.zip" })) {
    aws lambda update-function-code --region $region --function-name $f.name `
        --zip-file "fileb://$(Join-Path $out $f.zip)" --query "LastUpdateStatus" --output text | Out-Null
    aws lambda wait function-updated-v2 --region $region --function-name $f.name
    "updated $($f.name)"
}

# The site: precompressed copies are not uploaded (CloudFront compresses). .wasm needs its own type for
# streaming compilation; everything else gets its type from the extension.
$site = Join-Path $out "web/wwwroot"
aws s3 sync $site "s3://$bucket" --delete --exclude "*.br" --exclude "*.gz" --exclude "*.wasm" --only-show-errors
aws s3 sync $site "s3://$bucket" --exclude "*" --include "*.wasm" --content-type "application/wasm" --only-show-errors
aws cloudfront create-invalidation --distribution-id $distribution --paths "/*" --query "Invalidation.Id" --output text
"site uploaded to $bucket"
