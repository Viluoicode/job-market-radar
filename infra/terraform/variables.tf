variable "project" {
  description = "Name prefix for every resource."
  type        = string
  default     = "job-market-radar"
}

variable "region" {
  type    = string
  default = "ap-southeast-1"
}

# ---- Where the pipeline publishes Gold (its Terraform outputs). Values contain the account ID: keep
# ---- them in terraform.tfvars, which is not committed.

variable "pipeline_lake_bucket" {
  description = "Pipeline output lake_bucket."
  type        = string
}

variable "pipeline_reader_role_arn" {
  description = "Pipeline output dashboard_reader_role_arn: the read-only role the export function assumes."
  type        = string
}

variable "pipeline_gold_database" {
  type    = string
  default = "jobmarket_aws_gold_iceberg"
}

variable "pipeline_athena_workgroup" {
  type    = string
  default = "jobmarket-aws"
}

# ---- Radar

variable "github_repository" {
  description = "owner/name of the repository whose main branch may deploy code."
  type        = string
  default     = "Viluoicode/job-market-radar"
}

variable "db_instance_class" {
  type    = string
  default = "db.t4g.micro"
}

variable "db_engine_version" {
  type    = string
  default = "16.16"
}

variable "export_schedule" {
  description = "When the export runs, in Asia/Ho_Chi_Minh time. The pipeline starts at 01:00 and takes about 10 minutes."
  type        = string
  default     = "cron(30 2 * * ? *)"
}
