#!/bin/bash
# One-time HOST administrator step. Installs only the reviewed Softnet binary.
set -euo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin
test "$(id -u)" = 0
source=/opt/homebrew/Cellar/softnet/0.19.0/bin/softnet
expected=ab333619fc8bd7277837545e49a771baa994c01c3e8c14904ae4cc4c1f37269e
destination=/Library/PrivilegedHelperTools/fingertrap-softnet
printf '%s  %s\n' "$expected" "$source" | shasum -a 256 -c -
test ! -L "$destination"
test ! -L "$destination/softnet"
test ! -d "$destination/softnet"
/usr/bin/install -d -o root -g wheel -m 0755 "$destination"

# Verify inside a private directory on the destination filesystem so the
# old helper stays in place until the staged file is ready for atomic rename.
stage=$(mktemp -d "$destination/.install.XXXXXXXX")
trap 'rm -f "$stage/softnet"; rmdir "$stage"' EXIT
/usr/bin/install -o root -g wheel -m 0600 "$source" "$stage/softnet"
printf '%s  %s\n' "$expected" "$stage/softnet" | shasum -a 256 -c -
chmod 4755 "$stage/softnet"
mv -f "$stage/softnet" "$destination/softnet"
stat -f '%Su %Sg %Sp %N' "$destination/softnet"
