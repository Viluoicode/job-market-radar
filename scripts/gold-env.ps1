# Point Radar.Loader at the pipeline's published Gold, using that repo's Terraform outputs.
# Dot-source it so the variables stay in your shell:
#   . .\scripts\gold-env.ps1 -PipelineRepo "..\Job Market AWS Pipeline cloud"
# The values contain the AWS account ID, which is why they live in environment variables only.
param(
    [Parameter(Mandatory = $true)][string]$PipelineRepo
)
$infra = Join-Path $PipelineRepo "infra"
if (-not (Test-Path $infra)) { throw "No infra folder under $PipelineRepo" }

$env:Gold__LakeBucket = (terraform "-chdir=$infra" output -raw lake_bucket)
$env:Gold__ReaderRoleArn = (terraform "-chdir=$infra" output -raw dashboard_reader_role_arn)
$env:Gold__Database = (terraform "-chdir=$infra" output -raw gold_iceberg_database)
$env:Gold__Workgroup = (terraform "-chdir=$infra" output -raw athena_workgroup)
# Keep NuGet packages off the system drive (this machine's C: is nearly full).
if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = "D:\tools\nuget" }
Write-Host "Gold source set (database $env:Gold__Database, workgroup $env:Gold__Workgroup)."
