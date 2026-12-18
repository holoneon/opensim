
(
    set -euo pipefail
    umask 077
    dir=/etc/credstore.encrypted
    name=opensim-im-history-aes-key
    install -d -m 0700 "$dir"
    tmp=$(mktemp "$dir/$name.XXXXXX")
    trap 'rm -f -- "$tmp"' EXIT

    openssl rand -base64 32 |
        systemd-creds encrypt --name="$name" - - > "$tmp"
    ln -- "$tmp" "$dir/$name"
)

