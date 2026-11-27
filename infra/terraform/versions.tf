terraform {
  required_version = ">= 1.10" # S3 backend use_lockfile

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.70" # 6.x knows the dotnet10 Lambda runtime; the pipeline stack stays on 5.x
    }
    archive = {
      source  = "hashicorp/archive"
      version = "~> 2.7"
    }
    random = {
      source  = "hashicorp/random"
      version = "~> 3.6"
    }
  }

  # Same state bucket as the pipeline, its own key. The bucket name contains the AWS account ID, so it
  # comes from backend.hcl (not committed; copy backend.hcl.example):
  #   terraform -chdir=infra/terraform init -backend-config=backend.hcl
  backend "s3" {
    key          = "job-market-radar/terraform.tfstate"
    region       = "ap-southeast-1"
    encrypt      = true
    use_lockfile = true
  }
}

provider "aws" {
  region = var.region

  default_tags {
    tags = {
      Project   = var.project
      ManagedBy = "terraform"
    }
  }
}

data "aws_caller_identity" "current" {}
data "aws_partition" "current" {}
