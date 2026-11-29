# One HTTPS address for everything: the site from S3, /api/cv/* from the CV function, other /api/* and /health from
# the API function.
# Same origin for both, so the browser needs no CORS.

data "aws_cloudfront_cache_policy" "optimized" {
  name = "Managed-CachingOptimized"
}

data "aws_cloudfront_cache_policy" "disabled" {
  name = "Managed-CachingDisabled"
}

# Forward the query string and headers, but not Host: the function URL must see its own host name.
data "aws_cloudfront_origin_request_policy" "all_but_host" {
  name = "Managed-AllViewerExceptHostHeader"
}

data "aws_cloudfront_response_headers_policy" "security" {
  name = "Managed-SecurityHeadersPolicy"
}

resource "aws_cloudfront_origin_access_control" "s3" {
  name                              = "${var.project}-s3"
  origin_access_control_origin_type = "s3"
  signing_behavior                  = "always"
  signing_protocol                  = "sigv4"
}

resource "aws_cloudfront_origin_access_control" "lambda" {
  name                              = "${var.project}-lambda"
  origin_access_control_origin_type = "lambda"
  signing_behavior                  = "always"
  signing_protocol                  = "sigv4"
}

# Blazor routes (/jobs, /?role=...) are client-side: any path without a file extension gets index.html.
resource "aws_cloudfront_function" "spa" {
  name    = "${var.project}-spa-routes"
  runtime = "cloudfront-js-2.0"
  publish = true
  code    = <<-JS
    function handler(event) {
      var request = event.request;
      var last = request.uri.split('/').pop();
      if (last.indexOf('.') === -1) {
        request.uri = '/index.html';
      }
      return request;
    }
  JS
}

locals {
  function_origins = {
    api = replace(replace(aws_lambda_function_url.api.function_url, "https://", ""), "/", "")
    cv  = replace(replace(aws_lambda_function_url.cv.function_url, "https://", ""), "/", "")
  }
}

resource "aws_cloudfront_distribution" "site" {
  #checkov:skip=CKV_AWS_68:No WAF for now (about $8/month). Abuse limits come with rate limiting in Sprint 4.
  #checkov:skip=CKV2_AWS_47:Follows from CKV_AWS_68: no web ACL attached.
  #checkov:skip=CKV2_AWS_42:No custom domain yet; the default *.cloudfront.net certificate is used.
  #checkov:skip=CKV_AWS_174:The default certificate does not allow choosing a minimum TLS version; set it with a custom domain.
  #checkov:skip=CKV_AWS_86:No access logs: a public read-only site, and API errors are in the function's logs.
  #checkov:skip=CKV_AWS_310:One origin per path; S3 and Lambda are regional services without a second copy to fail over to.
  #checkov:skip=CKV_AWS_374:A public site for readers everywhere; no geo restriction.
  enabled             = true
  comment             = "Job Market Radar"
  default_root_object = "index.html"
  price_class         = "PriceClass_200" # includes Asia
  http_version        = "http2and3"
  is_ipv6_enabled     = true

  origin {
    origin_id                = "web"
    domain_name              = aws_s3_bucket.this["web"].bucket_regional_domain_name
    origin_access_control_id = aws_cloudfront_origin_access_control.s3.id
  }

  dynamic "origin" {
    for_each = local.function_origins
    content {
      origin_id                = origin.key
      domain_name              = origin.value
      origin_access_control_id = aws_cloudfront_origin_access_control.lambda.id
      custom_origin_config {
        http_port              = 80
        https_port             = 443
        origin_protocol_policy = "https-only"
        origin_ssl_protocols   = ["TLSv1.2"]
      }
    }
  }

  default_cache_behavior {
    target_origin_id           = "web"
    viewer_protocol_policy     = "redirect-to-https"
    allowed_methods            = ["GET", "HEAD"]
    cached_methods             = ["GET", "HEAD"]
    compress                   = true
    cache_policy_id            = data.aws_cloudfront_cache_policy.optimized.id
    response_headers_policy_id = data.aws_cloudfront_response_headers_policy.security.id
    function_association {
      event_type   = "viewer-request"
      function_arn = aws_cloudfront_function.spa.arn
    }
  }

  # First match wins, so the CV path comes before /api/*. It is the only path that accepts POST: the api function's
  # internal match endpoint is POST-only and therefore out of reach from here.
  ordered_cache_behavior {
    path_pattern               = "/api/cv/*"
    target_origin_id           = "cv"
    viewer_protocol_policy     = "https-only"
    allowed_methods            = ["GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE"] # CloudFront's only set with POST
    cached_methods             = ["GET", "HEAD"]
    compress                   = true
    cache_policy_id            = data.aws_cloudfront_cache_policy.disabled.id
    origin_request_policy_id   = data.aws_cloudfront_origin_request_policy.all_but_host.id
    response_headers_policy_id = data.aws_cloudfront_response_headers_policy.security.id
  }

  dynamic "ordered_cache_behavior" {
    for_each = ["/api/*", "/health"]
    content {
      path_pattern               = ordered_cache_behavior.value
      target_origin_id           = "api"
      viewer_protocol_policy     = "redirect-to-https"
      allowed_methods            = ["GET", "HEAD", "OPTIONS"]
      cached_methods             = ["GET", "HEAD"]
      compress                   = true
      cache_policy_id            = data.aws_cloudfront_cache_policy.disabled.id
      origin_request_policy_id   = data.aws_cloudfront_origin_request_policy.all_but_host.id
      response_headers_policy_id = data.aws_cloudfront_response_headers_policy.security.id
    }
  }

  restrictions {
    geo_restriction {
      restriction_type = "none"
    }
  }

  viewer_certificate {
    cloudfront_default_certificate = true # the xxxx.cloudfront.net address; a custom domain can come later
  }
}
