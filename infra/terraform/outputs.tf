output "site_url" {
  value = "https://${aws_cloudfront_distribution.site.domain_name}"
}

output "distribution_id" {
  value = aws_cloudfront_distribution.site.id
}

output "web_bucket" {
  value = aws_s3_bucket.this["web"].bucket
}

output "snapshots_bucket" {
  value = aws_s3_bucket.this["snapshots"].bucket
}

output "function_names" {
  value = { for k, f in aws_lambda_function.this : k => f.function_name }
}

output "export_role_arn" {
  description = "Add this to the pipeline's dashboard_reader_principal_arns so the export can read Gold."
  value       = aws_iam_role.function["export"].arn
}

output "deploy_role_arn" {
  description = "GitHub Actions secret AWS_DEPLOY_ROLE_ARN."
  value       = aws_iam_role.deploy.arn
}

output "database_endpoint" {
  value = aws_db_instance.main.address
}
