CREATE TABLE IF NOT EXISTS im_history (
    first_avatar CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    second_avatar CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    order_key BINARY(16) NOT NULL,
    msg_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    sender CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    created_at DATETIME(6) NOT NULL,
    nonce BINARY(12) NOT NULL,
    tag BINARY(16) NOT NULL,
    ciphertext BLOB NOT NULL,
    PRIMARY KEY (first_avatar, second_avatar, order_key),
    KEY im_history_by_second_avatar (second_avatar, first_avatar, order_key),
    KEY im_history_by_created_at (created_at)
) ENGINE=InnoDB;
