# Four functions, all .NET 10 on arm64. Terraform creates them with placeholder code; the code itself is
# deployed by scripts/deploy.ps1 or CI (update-function-code), so Terraform ignores later code changes.
#   api    - the public API behind CloudFront; in the VPC; signs in to Postgres with an IAM token
#   cv     - the CV upload: reads the PDF, embeds it with Bedrock, invokes api for the match; outside the VPC (ADR 004)
#   export - reads the pipeline's Gold (marker + Athena), embeds new postings with Bedrock, writes the snapshot
#            and embeddings files to S3; outside the VPC
#   load   - started by that file; writes Postgres; in the VPC

data "archive_file" "placeholder" {
  type                    = "zip"
  output_path             = "${path.module}/.build/placeholder.zip"
  source_content          = "Deployed by scripts/deploy.ps1"
  source_content_filename = "README.txt"
}

locals {
  db_host = aws_db_instance.main.address

  functions = {
    api = {
      handler     = "Radar.Api"
      memory      = 1769 # one whole vCPU: start-up is CPU work
      timeout     = 30
      in_vpc      = true
      description = "Radar public API (ASP.NET Core minimal API)"
      environment = {
        ASPNETCORE_ENVIRONMENT   = "Production"
        Radar__Mode              = "api"
        Database__IamAuth        = "true"
        ConnectionStrings__Radar = "Host=${local.db_host};Port=5432;Database=radar;Username=radar_api;SSL Mode=Require"
      }
    }
    cv = {
      handler     = "Radar.Api" # the same package as api, in another mode
      memory      = 1769
      timeout     = 30
      in_vpc      = false
      description = "CV matching: PDF to text to embedding, then the match through the api function"
      environment = {
        ASPNETCORE_ENVIRONMENT = "Production"
        Radar__Mode            = "cv"
        Cv__ApiFunction        = "${var.project}-api" # a name, not a reference: both are in this map
        Cv__UsageTable         = aws_dynamodb_table.usage.name
        Cv__DailyLimit         = tostring(var.cv_daily_limit)
      }
    }
    export = {
      handler     = "Radar.Loader"
      memory      = 1536
      timeout     = 600
      in_vpc      = false
      description = "Export the pipeline's published Gold to one snapshot file"
      environment = {
        RADAR_HANDLER       = "export"
        Gold__LakeBucket    = var.pipeline_lake_bucket
        Gold__ReaderRoleArn = var.pipeline_reader_role_arn
        Gold__Database      = var.pipeline_gold_database
        Gold__Workgroup     = var.pipeline_athena_workgroup
        Gold__Region        = var.region
        Snapshots__Bucket   = local.buckets.snapshots
        Embeddings__Enabled = "true"
      }
    }
    load = {
      handler     = "Radar.Loader"
      memory      = 1536 # first load used 850 of 1024 MB (28 Nov 2026)
      timeout     = 600  # the first vectors go into the HNSW index: 95 s for 9,047 on 2 CPUs, slower on t4g.micro
      in_vpc      = true
      description = "Load a Gold snapshot file into Postgres"
      environment = {
        RADAR_HANDLER     = "load"
        Snapshots__Bucket = local.buckets.snapshots
        Gold__Region      = var.region
        # The owner password lives only here (encrypted at rest by Lambda) and in Terraform state. Secrets
        # Manager would need a $7/month interface endpoint in this NAT-free VPC; see ADR 002.
        ConnectionStrings__Radar = "Host=${local.db_host};Port=5432;Database=radar;Username=radar_owner;Password=${random_password.db_owner.result};SSL Mode=Require"
      }
    }
  }
}

resource "aws_cloudwatch_log_group" "functions" {
  #checkov:skip=CKV_AWS_158:Encrypted with the CloudWatch-owned key; a customer key costs more than the logs and adds nothing for this data.
  #checkov:skip=CKV_AWS_338:Operational logs only; 30 days is enough to debug and keeps cost flat.
  for_each          = local.functions
  name              = "/aws/lambda/${var.project}-${each.key}"
  retention_in_days = 30
}

resource "aws_lambda_function" "this" {
  #checkov:skip=CKV_AWS_115:The account's whole Lambda concurrency is 10, the minimum AWS keeps unreserved, so nothing can be reserved per function.
  #checkov:skip=CKV_AWS_116:Async starts (schedule, S3 event) are retried twice; a failed night is retried by the next one, which re-exports the latest run. Error alarms come in Sprint 4.
  #checkov:skip=CKV_AWS_173:Environment encrypted at rest with the Lambda-owned key; a customer key costs more and the one secret (load) is also in Terraform state.
  #checkov:skip=CKV_AWS_272:Code is deployed only by the main-branch CI role (OIDC); code signing is not set up.
  for_each      = local.functions
  function_name = "${var.project}-${each.key}"
  description   = each.value.description
  role          = aws_iam_role.function[each.key].arn
  runtime       = "dotnet10"
  architectures = ["arm64"]
  handler       = each.value.handler
  memory_size   = each.value.memory
  timeout       = each.value.timeout

  filename         = data.archive_file.placeholder.output_path
  source_code_hash = data.archive_file.placeholder.output_base64sha256

  environment {
    variables = each.value.environment
  }

  dynamic "vpc_config" {
    for_each = each.value.in_vpc ? [1] : []
    content {
      subnet_ids         = aws_subnet.private[*].id
      security_group_ids = [aws_security_group.functions.id]
    }
  }

  logging_config {
    log_format = "Text"
    log_group  = aws_cloudwatch_log_group.functions[each.key].name
  }

  tracing_config {
    mode = "Active"
  }

  lifecycle {
    ignore_changes = [filename, source_code_hash]
  }
}

# ---- API and CV: function URLs that only CloudFront can call (IAM auth + origin access control).

resource "aws_lambda_function_url" "api" {
  function_name      = aws_lambda_function.this["api"].function_name
  authorization_type = "AWS_IAM"
}

resource "aws_lambda_function_url" "cv" {
  function_name      = aws_lambda_function.this["cv"].function_name
  authorization_type = "AWS_IAM"
}

resource "aws_lambda_permission" "api_url_from_cloudfront" {
  statement_id           = "CloudFrontInvokeFunctionUrl"
  action                 = "lambda:InvokeFunctionUrl"
  function_name          = aws_lambda_function.this["api"].function_name
  principal              = "cloudfront.amazonaws.com"
  source_arn             = aws_cloudfront_distribution.site.arn
  function_url_auth_type = "AWS_IAM"
}

resource "aws_lambda_permission" "api_from_cloudfront" {
  statement_id  = "CloudFrontInvokeFunction"
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.this["api"].function_name
  principal     = "cloudfront.amazonaws.com"
  source_arn    = aws_cloudfront_distribution.site.arn
}

resource "aws_lambda_permission" "cv_url_from_cloudfront" {
  statement_id           = "CloudFrontInvokeFunctionUrl"
  action                 = "lambda:InvokeFunctionUrl"
  function_name          = aws_lambda_function.this["cv"].function_name
  principal              = "cloudfront.amazonaws.com"
  source_arn             = aws_cloudfront_distribution.site.arn
  function_url_auth_type = "AWS_IAM"
}

resource "aws_lambda_permission" "cv_from_cloudfront" {
  statement_id  = "CloudFrontInvokeFunction"
  action        = "lambda:InvokeFunction"
  function_name = aws_lambda_function.this["cv"].function_name
  principal     = "cloudfront.amazonaws.com"
  source_arn    = aws_cloudfront_distribution.site.arn
}

# ---- Load: started by a new snapshot file.

resource "aws_lambda_permission" "load_from_s3" {
  statement_id   = "S3InvokeLoad"
  action         = "lambda:InvokeFunction"
  function_name  = aws_lambda_function.this["load"].function_name
  principal      = "s3.amazonaws.com"
  source_arn     = aws_s3_bucket.this["snapshots"].arn
  source_account = local.account_id
}

# ---- Export: every night, after the pipeline has published.

resource "aws_scheduler_schedule" "export" {
  #checkov:skip=CKV_AWS_297:The schedule's only payload is {"force": false}; an AWS-owned key is enough.
  name                         = "${var.project}-export"
  schedule_expression          = var.export_schedule
  schedule_expression_timezone = "Asia/Ho_Chi_Minh"
  flexible_time_window {
    mode = "OFF"
  }
  target {
    arn      = aws_lambda_function.this["export"].arn
    role_arn = aws_iam_role.scheduler.arn
    input    = jsonencode({ force = false })
    retry_policy {
      maximum_retry_attempts       = 2
      maximum_event_age_in_seconds = 3600
    }
  }
}

# ---- Keep warm: every five minutes one real match on api (code, connection and the pages the search reads) and a
# status call on cv. A cold pair took 11.7 s; this costs a few seconds of Lambda an hour and never calls Bedrock.

locals {
  # Any direction: the match is thrown away. The skills are the ones most CVs name.
  warm_vector = concat([1], [for i in range(1023) : 0])
  warm_calls = {
    api = {
      method = "POST"
      path   = "/internal/cv/match"
      body = jsonencode({
        text   = "Python, SQL, AWS, Docker, Kubernetes, Java, JavaScript, TypeScript, React, Go, Git, LLM, Spark, Kafka"
        vector = local.warm_vector
      })
    }
    cv = { method = "GET", path = "/api/cv/status", body = "" }
  }
}

resource "aws_scheduler_schedule" "keep_warm" {
  #checkov:skip=CKV_AWS_297:The payload is a fixed test request; an AWS-owned key is enough.
  for_each            = local.warm_calls
  name                = "${var.project}-keep-warm-${each.key}"
  schedule_expression = "rate(5 minutes)"
  flexible_time_window {
    mode = "OFF"
  }
  target {
    arn      = aws_lambda_function.this[each.key].arn
    role_arn = aws_iam_role.scheduler.arn
    # The HTTP API event (payload 2.0) the function's host reads; see LambdaCvMatcher.Event.
    input = jsonencode({
      version        = "2.0"
      routeKey       = "$default"
      rawPath        = each.value.path
      rawQueryString = ""
      headers        = { "content-type" = "application/json" }
      requestContext = {
        routeKey   = "$default"
        stage      = "$default"
        requestId  = "keep-warm"
        timeEpoch  = 0
        domainName = "internal"
        http = {
          method    = each.value.method
          path      = each.value.path
          protocol  = "HTTP/1.1"
          sourceIp  = "127.0.0.1"
          userAgent = "keep-warm"
        }
      }
      body            = each.value.body
      isBase64Encoded = false
    })
    retry_policy {
      maximum_retry_attempts       = 0
      maximum_event_age_in_seconds = 60
    }
  }
}
