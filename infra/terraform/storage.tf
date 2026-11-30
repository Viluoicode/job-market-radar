# Two private buckets: the built site (read by CloudFront only) and the exported Gold snapshots (written by
# the export function, read by the load function).

locals {
  account_id = data.aws_caller_identity.current.account_id
  buckets = {
    web       = "${var.project}-${local.account_id}-${var.region}-web"
    snapshots = "${var.project}-${local.account_id}-${var.region}-snapshots"
  }
}

resource "aws_s3_bucket" "this" {
  #checkov:skip=CKV2_AWS_6:Public access block is set for both buckets by aws_s3_bucket_public_access_block.this (for_each).
  #checkov:skip=CKV_AWS_144:Both buckets hold rebuildable data (the site from git, snapshots from Gold); replication would double storage for nothing.
  #checkov:skip=CKV_AWS_145:SSE-S3 encryption; a customer KMS key adds cost and per-request charges for public site files.
  #checkov:skip=CKV_AWS_18:Access logs not kept: the site is public and CloudFront fronts it; snapshots are read by one function.
  #checkov:skip=CKV_AWS_21:No versioning: every object can be rebuilt (site from git, snapshot from the pipeline's pinned Gold).
  #checkov:skip=CKV2_AWS_61:The web bucket is replaced on each deploy; the snapshots bucket has a 30-day expiry rule.
  #checkov:skip=CKV2_AWS_62:Only the snapshots bucket needs events (it starts the load function); the web bucket needs none.
  for_each = local.buckets
  bucket   = each.value
}

resource "aws_s3_bucket_public_access_block" "this" {
  for_each                = aws_s3_bucket.this
  bucket                  = each.value.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_ownership_controls" "this" {
  for_each = aws_s3_bucket.this
  bucket   = each.value.id
  rule {
    object_ownership = "BucketOwnerEnforced"
  }
}

resource "aws_s3_bucket_server_side_encryption_configuration" "this" {
  for_each = aws_s3_bucket.this
  bucket   = each.value.id
  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm = "AES256"
    }
  }
}

# One snapshot per nightly run; a month is plenty to reload or compare.
resource "aws_s3_bucket_lifecycle_configuration" "snapshots" {
  bucket = aws_s3_bucket.this["snapshots"].id
  rule {
    id     = "expire-snapshots"
    status = "Enabled"
    filter {}
    expiration {
      days = 30
    }
    abort_incomplete_multipart_upload {
      days_after_initiation = 1
    }
  }
}

data "aws_iam_policy_document" "web_bucket" {
  statement {
    sid       = "CloudFrontReadsTheSite"
    actions   = ["s3:GetObject"]
    resources = ["${aws_s3_bucket.this["web"].arn}/*"]
    principals {
      type        = "Service"
      identifiers = ["cloudfront.amazonaws.com"]
    }
    condition {
      test     = "StringEquals"
      variable = "AWS:SourceArn"
      values   = [aws_cloudfront_distribution.site.arn]
    }
  }
  statement {
    sid       = "TlsOnly"
    effect    = "Deny"
    actions   = ["s3:*"]
    resources = [aws_s3_bucket.this["web"].arn, "${aws_s3_bucket.this["web"].arn}/*"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
}

data "aws_iam_policy_document" "snapshots_bucket" {
  statement {
    sid       = "TlsOnly"
    effect    = "Deny"
    actions   = ["s3:*"]
    resources = [aws_s3_bucket.this["snapshots"].arn, "${aws_s3_bucket.this["snapshots"].arn}/*"]
    principals {
      type        = "*"
      identifiers = ["*"]
    }
    condition {
      test     = "Bool"
      variable = "aws:SecureTransport"
      values   = ["false"]
    }
  }
}

resource "aws_s3_bucket_policy" "web" {
  bucket     = aws_s3_bucket.this["web"].id
  policy     = data.aws_iam_policy_document.web_bucket.json
  depends_on = [aws_s3_bucket_public_access_block.this]
}

resource "aws_s3_bucket_policy" "snapshots" {
  bucket     = aws_s3_bucket.this["snapshots"].id
  policy     = data.aws_iam_policy_document.snapshots_bucket.json
  depends_on = [aws_s3_bucket_public_access_block.this]
}

# A new snapshot starts the load function.
resource "aws_s3_bucket_notification" "snapshots" {
  bucket = aws_s3_bucket.this["snapshots"].id
  lambda_function {
    lambda_function_arn = aws_lambda_function.this["load"].arn
    events              = ["s3:ObjectCreated:*"]
    filter_prefix       = "gold/"
    filter_suffix       = ".json.gz"
  }
  depends_on = [aws_lambda_permission.load_from_s3]
}

# CV uploads per UTC day, one item per day: the shared cap on paid model calls (ADR 004).
resource "aws_dynamodb_table" "usage" {
  #checkov:skip=CKV_AWS_28:A day's count is worthless the next day; nothing to restore.
  #checkov:skip=CKV_AWS_119:Encrypted with the DynamoDB-owned key; the items are a date and a number.
  #checkov:skip=CKV2_AWS_16:On-demand billing: no capacity to scale.
  name         = "${var.project}-usage"
  billing_mode = "PAY_PER_REQUEST"
  hash_key     = "day"

  attribute {
    name = "day"
    type = "S"
  }

  ttl {
    attribute_name = "expires_at"
    enabled        = true
  }
}
