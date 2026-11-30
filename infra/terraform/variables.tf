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
  # GitHub's OIDC subject names the owner and repository with their numeric ids ("owner@id/name@id"), so a
  # deleted repository recreated under the same name cannot deploy. Read from CloudTrail, 28 Nov 2026.
  description = "Repository whose main branch may deploy code, as it appears in the OIDC sub claim."
  type        = string
  default     = "Viluoicode@223611814/job-market-radar@1473069644"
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

variable "cv_daily_limit" {
  description = "CV uploads per UTC day, over all instances. 0 switches CV matching off."
  type        = number
  default     = 200 # about $0.06 a day at most
  validation {
    condition     = var.cv_daily_limit >= 0 && floor(var.cv_daily_limit) == var.cv_daily_limit
    error_message = "A whole number, 0 or more."
  }
}
