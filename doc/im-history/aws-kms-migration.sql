CREATE TABLE IF NOT EXISTS im_history_aws_keys (
    key_day DATE NOT NULL,
    kms_key_arn VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    wrapped_key TEXT CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY (key_day)
) ENGINE=InnoDB;

ALTER TABLE im_history ADD COLUMN IF NOT EXISTS aws_key_day DATE NULL;
