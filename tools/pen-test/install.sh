#!/bin/sh
# Records each requested version, so checks can see what an image installed.
set -eu
mkdir -p /opt/pen-test
for version in "$@"; do
  : >"/opt/pen-test/$version"
done
install -m 0755 /pen-recipe/pen-test.sh /usr/local/bin/pen-test
