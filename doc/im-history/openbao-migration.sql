CREATE TABLE IF NOT EXISTS im_history_keys (
    key_day DATE NOT NULL,
    transit_key VARCHAR(201) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    wrapped_key TEXT CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY (key_day)
) ENGINE=InnoDB;

ALTER TABLE im_history ADD COLUMN IF NOT EXISTS key_day DATE NULL;
