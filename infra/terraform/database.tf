# PostgreSQL 16 with pgvector on the smallest instance. Private, encrypted, TLS required.
# Two logins: the owner (password, used only by the load function to migrate and write) and radar_api
# (IAM token, SELECT only, created by the Loader; see src/Radar.Loader/DatabaseRoles.cs).

resource "random_password" "db_owner" {
  length           = 32
  special          = true
  override_special = "-_=+.:" # characters RDS and connection strings both accept
}

resource "aws_db_subnet_group" "main" {
  name       = var.project
  subnet_ids = aws_subnet.private[*].id
}

resource "aws_db_parameter_group" "main" {
  name   = "${var.project}-pg16"
  family = "postgres16"

  parameter {
    name         = "rds.force_ssl"
    value        = "1"
    apply_method = "pending-reboot" # a static parameter; RDS stores it this way, so any other value re-plans forever
  }
  parameter {
    name  = "random_page_cost"
    value = "1.1" # gp3 is an SSD; the default of 4 assumes a disk and makes full-text search skip its index
  }
  parameter {
    name  = "log_min_duration_statement"
    value = "1000" # log statements slower than 1 s
  }
  parameter {
    name  = "log_parameter_max_length"
    value = "0" # without their values: a CV match's parameters are the CV's vector and skills, which are never stored
  }
}

resource "aws_db_instance" "main" {
  #checkov:skip=CKV_AWS_157:Single-AZ on purpose: Multi-AZ doubles the cost of a database that the nightly load can rebuild from Gold.
  #checkov:skip=CKV_AWS_118:Enhanced monitoring adds per-second OS metrics we do not use; standard RDS metrics and the slow-query log are on.
  #checkov:skip=CKV_AWS_353:Performance Insights kept off on the smallest instance; slow statements are logged (log_min_duration_statement).
  identifier     = var.project
  engine         = "postgres"
  engine_version = var.db_engine_version
  instance_class = var.db_instance_class

  db_name  = "radar"
  username = "radar_owner"
  password = random_password.db_owner.result

  allocated_storage     = 20
  max_allocated_storage = 40
  storage_type          = "gp3"
  storage_encrypted     = true

  db_subnet_group_name                = aws_db_subnet_group.main.name
  vpc_security_group_ids              = [aws_security_group.database.id]
  publicly_accessible                 = false
  multi_az                            = false
  parameter_group_name                = aws_db_parameter_group.main.name
  iam_database_authentication_enabled = true

  backup_retention_period    = 7
  backup_window              = "19:00-19:30" # 02:00-02:30 UTC+7, before the nightly load
  maintenance_window         = "sun:20:00-sun:20:30"
  auto_minor_version_upgrade = true
  copy_tags_to_snapshot      = true
  deletion_protection        = true
  skip_final_snapshot        = false
  final_snapshot_identifier  = "${var.project}-final"

  enabled_cloudwatch_logs_exports = ["postgresql"]

  depends_on = [aws_cloudwatch_log_group.database] # our retention, not the never-expire default
}

resource "aws_cloudwatch_log_group" "database" {
  #checkov:skip=CKV_AWS_158:Encrypted with the CloudWatch-owned key; a customer key costs more than the logs and adds nothing for this data.
  #checkov:skip=CKV_AWS_338:Operational logs only; 30 days is enough to debug and keeps cost flat.
  name              = "/aws/rds/instance/${var.project}/postgresql"
  retention_in_days = 30
}
