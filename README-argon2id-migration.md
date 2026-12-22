# Holoneon OpenSimulator — Argon2id password migration

## Purpose and compatibility

Improve password storage in the OpenSimulator authentication database while
keeping existing Firestorm and other OpenSim viewers compatible.

The legacy viewer login protocol supplies a lowercase, 32-character hexadecimal
MD5 digest of the password (typically prefixed with `$1$` on the wire).
OpenSimulator removes the prefix before password verification.

For legacy accounts, the database stores:

```text
passwordHash = MD5(MD5(password) + ":" + passwordSalt)
```

For migrated accounts, the database stores:

```text
passwordVerifier = Argon2id(lowercase_hex_MD5(password), random_salt)
```

Do not feed the previous **salted** MD5 hash into Argon2id. Use the
32-character ASCII hexadecimal viewer digest, without the `$1$` prefix.
PHP examples below accept the original password, not the viewer digest.
Use the same password bytes as the viewer; do not trim, lowercase, or otherwise
transform the original password.

This improves protection against offline guessing after a database compromise.
It does not remove MD5 or its password-equivalent credential from the legacy
login protocol. HTTPS login is required to protect that credential in transit.
MFA and a modern login protocol are separate future improvements.

## 1. Server requirements

On Debian 13, install the native libsodium runtime on the Robust host:

```sh
sudo apt install libsodium23
ldconfig -p | grep libsodium
```

The Linux verification patch uses `libsodium.so.23` through .NET P/Invoke.
The C# declaration should use `System.Lazy<bool>` to avoid conflicts with
OpenSim.Framework.Lazy and OpenMetaverse.Lazy.

PHP 8.x must support Argon2id through its password hashing API. Check the
PHP runtime actually used by the website (not only a different CLI version).

```sh
php -r 'var_export(password_algos()); echo PHP_EOL;'
```

The output must include `argon2id`. No PHP database credentials are needed
for the examples in this document; use your application's existing PDO
connection with exceptions and preferably native prepared statements.

### Current implementation status

The initial OpenSimulator patch reads and verifies Argon2id credentials but
does not create them or automatically migrate existing accounts. It accepts
the fixed PHC parameters listed below. The existing OpenSim and PHP password
creation, change, reset, and administrative write paths must all be updated
before migrating production users.

Until then, use disposable accounts on the development grid only. The
legacy administrative impersonation path is disabled for migrated accounts
by the initial patch. Existing web-login-key authentication is a separate
mechanism; this update does not implement MFA or revoke existing sessions.

## 2. MySQL / MariaDB schema migration

Back up the authentication database securely before changing the schema.
Restrict access to backups because they contain credential material.

For MariaDB, the following is safe to run if the column already exists:

```sql
ALTER TABLE `auth`
    ADD COLUMN IF NOT EXISTS `passwordVerifier`
    VARCHAR(512)
    CHARACTER SET ascii
    COLLATE ascii_bin
    DEFAULT NULL;
```

For MySQL versions without `ADD COLUMN IF NOT EXISTS`, first check:

```sql
SHOW COLUMNS FROM `auth` LIKE 'passwordVerifier';
```

If the column does not exist, run:

```sql
ALTER TABLE `auth`
    ADD COLUMN `passwordVerifier` VARCHAR(512)
    CHARACTER SET ascii COLLATE ascii_bin DEFAULT NULL;
```

Verify the definition:

```sql
SHOW CREATE TABLE `auth`\G
```

The existing `passwordHash` and `passwordSalt` columns remain in place.

| Column | Legacy account | Migrated account |
| --- | --- | --- |
| passwordHash | Existing salted MD5 hash | Empty string |
| passwordSalt | Existing legacy salt | Empty string |
| passwordVerifier | NULL (or empty string) | Argon2id PHC string |
| webLoginKey | Unchanged by schema migration | Managed separately |
| accountType | Unchanged | Unchanged |

**Authentication rule:** a nonempty passwordVerifier is authoritative. If
verification fails, or the verifier is malformed or unsupported, reject the
password; do not fall back to MD5.

## 3. Argon2id parameters

| Parameter | Value |
| --- | --- |
| Algorithm | Argon2id, version 19 (0x13) |
| Memory | 65536 KiB (64 MiB) |
| Time cost | 3 |
| Parallelism | 1 |
| Random salt | 16 bytes |
| Hash | 32 bytes |

The resulting PHC string begins with:

```text
$argon2id$v=19$m=65536,t=3,p=1$
```

The salt and hash follow the prefix, encoded in unpadded Base64. The salt is
generated automatically by PHP's password_hash(). Never supply a fixed salt.

The initial OpenSimulator patch validates this exact format and allows up to
four concurrent Argon2id operations per process (approximately 256 MiB of
hashing memory, plus overhead). PHP workers have their own memory and
concurrency limits; benchmark and rate-limit authentication and reset requests.
Changing these parameters requires coordinated changes to both C# and PHP.

## 4. PHP: create and verify a password verifier

Place these helpers in a shared PHP module so that registration, login,
password changes, and password resets use the same rules.

```php
<?php
declare(strict_types=1);

function isSupportedVerifier(string $verifier): bool
{
    return strlen($verifier) <= 127
        && preg_match(
            '~\A\$argon2id\$v=19\$m=65536,t=3,p=1\$'
            . '[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}\z~D',
            $verifier
        ) === 1;
}

function createPasswordVerifier(
    #[\SensitiveParameter] string $password
): string {
    if (!in_array('argon2id', password_algos(), true)) {
        throw new RuntimeException('Argon2id is unavailable');
    }

    // md5() defaults to lowercase hexadecimal (not raw binary).
    $viewerHash = md5($password);

    $verifier = password_hash($viewerHash, PASSWORD_ARGON2ID, [
        'memory_cost' => 65536, // KiB
        'time_cost'   => 3,
        'threads'     => 1,
    ]);

    // Reject unexpected parameters rather than storing a verifier that
    // the OpenSimulator verification patch cannot read.
    if (!isSupportedVerifier($verifier)) {
        throw new RuntimeException('Unsupported Argon2id format');
    }

    return $verifier;
}

function verifyAuthPassword(
    #[\SensitiveParameter] string $password,
    #[\SensitiveParameter] array $auth
): bool {
    // Require this column to have been selected; do not silently downgrade
    // if an old query or missing schema omitted it.
    if (!array_key_exists('passwordVerifier', $auth)) {
        return false;
    }

    $verifier = $auth['passwordVerifier'];

    if ($verifier !== null && $verifier !== '') {
        // A nonempty modern verifier is authoritative.
        if (!is_string($verifier) || !isSupportedVerifier($verifier)) {
            return false;
        }

        if (!in_array('argon2id', password_algos(), true)) {
            return false;
        }

        return password_verify(md5($password), $verifier);
    }

    // Legacy account: reproduce OpenSimulator's salted MD5 verification.
    $legacyHash = $auth['passwordHash'] ?? '';
    $legacySalt = $auth['passwordSalt'] ?? '';

    if (!is_string($legacyHash) || !is_string($legacySalt)
        || preg_match('/\A[0-9a-fA-F]{32}\z/', $legacyHash) !== 1) {
        return false;
    }

    $candidate = md5(md5($password) . ':' . $legacySalt);

    return hash_equals($legacyHash, $candidate);
}
```

No plaintext passwords, viewer digests, password verifiers, salts, or login
tokens should be logged. Treat verifier strings and database snapshots as
sensitive. `SensitiveParameter` reduces exposure in PHP stack traces but
does not sanitize explicit application logging.

### Example: check a database account's password

The following assumes that `$pdo`, `$avatarUuid`, and `$password` are
already supplied by your application. Return a generic authentication failure
to callers, whether the account exists or the password is incorrect.

```php
$stmt = $pdo->prepare(
    'SELECT passwordVerifier, passwordHash, passwordSalt
       FROM auth WHERE UUID = :uuid'
);
$stmt->execute(['uuid' => $avatarUuid]);
$auth = $stmt->fetch(PDO::FETCH_ASSOC);

$valid = $auth !== false && verifyAuthPassword($password, $auth);
```

A successful password check alone is not authorization to bypass MFA,
account restrictions, or other login requirements.

## 5. PHP: write a new password or reset a password

This example updates an **existing** auth row using a single SQL statement.
The caller must already have authorized the action (for example, validated
the current password plus required MFA, or consumed a valid single-use
password-reset token). Do not expose this function as an unauthenticated
HTTP endpoint.

```php
function writeAuthPassword(
    PDO $pdo,
    string $avatarUuid,
    #[\SensitiveParameter] string $newPassword
): bool {
    // Generate the complete verifier before touching the database.
    $verifier = createPasswordVerifier($newPassword);

    // Atomically replace the credential and clear the old MD5 fields.
    $stmt = $pdo->prepare(
        "UPDATE auth
            SET passwordVerifier = :verifier,
                passwordHash = '',
                passwordSalt = ''
          WHERE UUID = :uuid"
    );

    $stmt->execute([
        'verifier' => $verifier,
        'uuid'     => $avatarUuid,
    ]);

    return $stmt->rowCount() === 1;
}
```

Use `writeAuthPassword()` only after enforcing the site's password policy,
authorization, CSRF controls, HTTPS, and request rate limits. Coordinate
reset-token consumption, credential update, and revocation of old web login
keys and sessions under the application's password-reset transaction or
equivalent concurrency controls. For a change authorized by an old password,
use a compare-and-swap against the credential that was verified (see the next
section) so a concurrent reset cannot be overwritten by a stale request.

For a newly registered account, create the account and its auth row in the
existing registration transaction. Initialize its passwordVerifier using
createPasswordVerifier(), and set passwordHash and passwordSalt to empty
strings. Do not write a backup MD5 hash. Preserve the existing accountType
and web-login-key initialization rules.

## 6. Optional PHP migration on successful legacy login

Once all authentication readers and password writers have been updated,
legacy accounts may be migrated after successfully verifying the original
password. The following helper assumes the auth row was fetched from the
database as shown in section 4.

```php
function migrateLegacyPassword(
    PDO $pdo,
    string $avatarUuid,
    #[\SensitiveParameter] string $password,
    #[\SensitiveParameter] array $auth
): bool {
    if (!array_key_exists('passwordVerifier', $auth)
        || ($auth['passwordVerifier'] !== null
            && $auth['passwordVerifier'] !== '')
        || !verifyAuthPassword($password, $auth)) {
        return false;
    }

    $verifier = createPasswordVerifier($password);

    // Compare-and-swap: migrate only the exact legacy credential verified.
    // Never overwrite a password reset or another migration that has
    // occurred since the SELECT. Binary comparisons avoid collation folding.
    $stmt = $pdo->prepare(
        "UPDATE auth
            SET passwordVerifier = :verifier,
                passwordHash = '',
                passwordSalt = ''
          WHERE UUID = :uuid
            AND (passwordVerifier IS NULL OR passwordVerifier = '')
            AND BINARY passwordHash = BINARY :oldHash
            AND BINARY passwordSalt = BINARY :oldSalt"
    );

    $stmt->execute([
        'verifier' => $verifier,
        'uuid'     => $avatarUuid,
        'oldHash'  => $auth['passwordHash'],
        'oldSalt'  => $auth['passwordSalt'],
    ]);

    return $stmt->rowCount() === 1;
}
```

A false return must not be interpreted as a successful migration. If the
conditional write did not update a row, reread the auth record and reverify
the password against the current credential before proceeding with login.
Handle database errors separately and never fall back to a weaker scheme.
If the credential changed concurrently, deny the stale login.

For password-based web logins, enforce all required account policies and MFA
before issuing a session. The Robust-side automatic migration must use
equivalent atomic update semantics and operate on the incoming viewer digest
directly (without a second MD5 of that digest).

## 7. Development smoke test

With the shared helpers loaded, verify that PHP produces the exact expected
format and rejects a bad test password. Use a disposable password only.

```php
$testPassword = 'Holoneon-Disposable-Test-Only-123!';
$verifier = createPasswordVerifier($testPassword);
$test = [
    'passwordVerifier' => $verifier,
    'passwordHash' => md5(md5('Old-Test-Password') . ':test-salt'),
    'passwordSalt' => 'test-salt',
];

if (!verifyAuthPassword($testPassword, $test)
    || verifyAuthPassword('wrong-password', $test)
    || verifyAuthPassword('Old-Test-Password', $test)) {
    throw new RuntimeException('Argon2id verification test failed');
}

echo "PHP verification test passed\n";
```

On the development grid:

- Create a disposable avatar with a known legacy password.
- Confirm it can log in with unmodified Firestorm.
- Generate a verifier for a different test password using createPasswordVerifier().
- Temporarily set the test avatar's passwordVerifier while leaving its legacy
  fields unchanged, to prove that an old password cannot bypass Argon2id.
- Confirm the new password works, the old password fails, and an incorrect
  password fails.
- Test a malformed nonempty verifier and confirm it fails closed.
- Restore the disposable test account's verifier to NULL **only if its original
  legacy credential is still intact**, or delete the disposable account.
- Test upgraded password writes and concurrent resets before enabling migration.

The production password-writing helper clears legacy fields. Do not clear a
production account's MD5 fields until every login and reset path supports
Argon2id. Do not roll back to an old server binary after migration: old code
cannot authenticate accounts whose legacy hashes were removed. Do not retain
weak database hashes simply to facilitate a rollback; plan a recovery/reset
procedure instead.

## 8. Monitor migration progress

Report aggregate counts without exposing credential material:

```sql
SELECT
    COUNT(*) AS total_accounts,
    SUM(CASE WHEN passwordVerifier IS NOT NULL
                  AND passwordVerifier <> '' THEN 1 ELSE 0 END)
        AS modern_verifiers,
    SUM(CASE WHEN (passwordVerifier IS NULL OR passwordVerifier = '')
                  AND passwordHash <> '' THEN 1 ELSE 0 END)
        AS legacy_accounts,
    SUM(CASE WHEN passwordVerifier IS NOT NULL
                  AND passwordVerifier <> ''
                  AND (passwordHash <> '' OR passwordSalt <> '')
             THEN 1 ELSE 0 END)
        AS modern_with_legacy_fields
FROM auth;
```

After the full migration is enabled, modern_with_legacy_fields should be zero.
These counts indicate storage state, not whether each credential is valid.

## 9. References

- [PHP password_hash()](https://www.php.net/manual/en/function.password-hash.php)
- [PHP password_verify()](https://www.php.net/manual/en/function.password-verify.php)
- [PHP hash_equals()](https://www.php.net/manual/en/function.hash-equals.php)
- [Libsodium password hashing API](https://doc.libsodium.org/password_hashing/default_phf)
- [MariaDB ALTER TABLE](https://mariadb.com/docs/server/reference/sql-statements/data-definition/alter/alter-table)
- [OWASP Password Storage Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html)


