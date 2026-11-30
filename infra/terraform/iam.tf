# One role per function, each with only what that function does.

locals {
  # BedrockEmbeddingClient.ModelId in src/Radar.Infrastructure.
  embedding_model_arn = "arn:${data.aws_partition.current.partition}:bedrock:${var.region}::foundation-model/cohere.embed-multilingual-v3"
}

data "aws_iam_policy_document" "lambda_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["lambda.amazonaws.com"]
    }
  }
}

resource "aws_iam_role" "function" {
  for_each           = local.functions
  name               = "${var.project}-${each.key}"
  assume_role_policy = data.aws_iam_policy_document.lambda_assume.json
}

# Logs: each function writes only its own log group.
data "aws_iam_policy_document" "logs" {
  for_each = local.functions
  statement {
    actions   = ["logs:CreateLogStream", "logs:PutLogEvents"]
    resources = ["${aws_cloudwatch_log_group.functions[each.key].arn}:*"]
  }
}

resource "aws_iam_role_policy" "logs" {
  for_each = local.functions
  name     = "logs"
  role     = aws_iam_role.function[each.key].id
  policy   = data.aws_iam_policy_document.logs[each.key].json
}

# X-Ray: each function records its own trace segments.
resource "aws_iam_role_policy_attachment" "xray" {
  for_each   = local.functions
  role       = aws_iam_role.function[each.key].name
  policy_arn = "arn:${data.aws_partition.current.partition}:iam::aws:policy/AWSXRayDaemonWriteAccess"
}

# VPC functions need network interfaces in the private subnets (AWS-managed policy for exactly this).
resource "aws_iam_role_policy_attachment" "vpc" {
  for_each   = { for k, v in local.functions : k => v if v.in_vpc }
  role       = aws_iam_role.function[each.key].name
  policy_arn = "arn:${data.aws_partition.current.partition}:iam::aws:policy/service-role/AWSLambdaVPCAccessExecutionRole"
}

# api: sign in to Postgres as radar_api with an IAM token. Nothing else.
data "aws_iam_policy_document" "api" {
  statement {
    actions = ["rds-db:connect"]
    resources = [
      "arn:${data.aws_partition.current.partition}:rds-db:${var.region}:${local.account_id}:dbuser:${aws_db_instance.main.resource_id}/radar_api",
    ]
  }
}

resource "aws_iam_role_policy" "api" {
  name   = "database"
  role   = aws_iam_role.function["api"].id
  policy = data.aws_iam_policy_document.api.json
}

# cv: count the upload, embed with one model, and start the api function. No Postgres, no S3.
data "aws_iam_policy_document" "cv" {
  statement {
    sid       = "EmbedTheCv"
    actions   = ["bedrock:InvokeModel"]
    resources = [local.embedding_model_arn]
  }
  statement {
    sid       = "CountTheUpload"
    actions   = ["dynamodb:UpdateItem"]
    resources = [aws_dynamodb_table.usage.arn]
  }
  statement {
    sid       = "AskTheApiForTheMatch"
    actions   = ["lambda:InvokeFunction"]
    resources = [aws_lambda_function.this["api"].arn]
  }
}

resource "aws_iam_role_policy" "cv" {
  name   = "embed-and-match"
  role   = aws_iam_role.function["cv"].id
  policy = data.aws_iam_policy_document.cv.json
}

# export: become the pipeline's read-only reader for Gold; embed postings; write snapshot and embeddings files.
data "aws_iam_policy_document" "export" {
  statement {
    sid       = "ReadGoldAsThePipelineReader"
    actions   = ["sts:AssumeRole"]
    resources = [var.pipeline_reader_role_arn]
  }
  statement {
    sid       = "EmbedPostings"
    actions   = ["bedrock:InvokeModel"]
    resources = [local.embedding_model_arn]
  }
  statement {
    sid       = "WriteSnapshots"
    actions   = ["s3:PutObject", "s3:GetObject"]
    resources = ["${aws_s3_bucket.this["snapshots"].arn}/gold/*"]
  }
  statement {
    sid       = "SeeWhetherARunIsExported" # without ListBucket a missing object answers 403, not 404
    actions   = ["s3:ListBucket"]
    resources = [aws_s3_bucket.this["snapshots"].arn]
  }
}

resource "aws_iam_role_policy" "export" {
  name   = "gold-export"
  role   = aws_iam_role.function["export"].id
  policy = data.aws_iam_policy_document.export.json
}

# load: read snapshot files. Its database login is the owner password in its environment.
data "aws_iam_policy_document" "load" {
  statement {
    actions   = ["s3:GetObject"]
    resources = ["${aws_s3_bucket.this["snapshots"].arn}/gold/*"]
  }
}

resource "aws_iam_role_policy" "load" {
  name   = "snapshots-read"
  role   = aws_iam_role.function["load"].id
  policy = data.aws_iam_policy_document.load.json
}

# The schedules may start the export function (nightly) and keep the two public functions warm, nothing else.
data "aws_iam_policy_document" "scheduler_assume" {
  statement {
    actions = ["sts:AssumeRole"]
    principals {
      type        = "Service"
      identifiers = ["scheduler.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "aws:SourceAccount"
      values   = [local.account_id]
    }
  }
}

resource "aws_iam_role" "scheduler" {
  name               = "${var.project}-scheduler"
  assume_role_policy = data.aws_iam_policy_document.scheduler_assume.json
}

resource "aws_iam_role_policy" "scheduler" {
  name = "start-export" # kept: renaming would replace it
  role = aws_iam_role.scheduler.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [{
      Effect   = "Allow"
      Action   = "lambda:InvokeFunction"
      Resource = [for f in ["export", "api", "cv"] : aws_lambda_function.this[f].arn]
    }]
  })
}

# ---- GitHub Actions deploys code from main, through OIDC (no stored keys). Terraform changes stay manual.

data "aws_iam_openid_connect_provider" "github" {
  url = "https://token.actions.githubusercontent.com"
}

data "aws_iam_policy_document" "deploy_assume" {
  statement {
    actions = ["sts:AssumeRoleWithWebIdentity"]
    principals {
      type        = "Federated"
      identifiers = [data.aws_iam_openid_connect_provider.github.arn]
    }
    condition {
      test     = "StringEquals"
      variable = "token.actions.githubusercontent.com:aud"
      values   = ["sts.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "token.actions.githubusercontent.com:sub"
      values   = ["repo:${var.github_repository}:ref:refs/heads/main"]
    }
  }
}

resource "aws_iam_role" "deploy" {
  name                 = "${var.project}-github-deploy"
  assume_role_policy   = data.aws_iam_policy_document.deploy_assume.json
  max_session_duration = 3600
}

data "aws_iam_policy_document" "deploy" {
  statement {
    sid       = "UpdateFunctionCode"
    actions   = ["lambda:UpdateFunctionCode", "lambda:GetFunction", "lambda:GetFunctionConfiguration"]
    resources = [for f in aws_lambda_function.this : f.arn]
  }
  statement {
    sid       = "PublishSite"
    actions   = ["s3:PutObject", "s3:DeleteObject", "s3:GetObject"]
    resources = ["${aws_s3_bucket.this["web"].arn}/*"]
  }
  statement {
    sid       = "ListSite"
    actions   = ["s3:ListBucket"]
    resources = [aws_s3_bucket.this["web"].arn]
  }
  statement {
    sid       = "RefreshCdn"
    actions   = ["cloudfront:CreateInvalidation", "cloudfront:GetInvalidation"]
    resources = [aws_cloudfront_distribution.site.arn]
  }
}

resource "aws_iam_role_policy" "deploy" {
  name   = "deploy-code"
  role   = aws_iam_role.deploy.id
  policy = data.aws_iam_policy_document.deploy.json
}
