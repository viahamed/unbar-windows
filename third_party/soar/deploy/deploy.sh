#!/usr/bin/env bash
# Deploys a released soar-server to a host running deploy/soar.service. See DEPLOY.md.
#
#   deploy/deploy.sh HOST VERSION    build VERSION (a tag, e.g. v0.2.6), stage it, swap, restart
#   deploy/deploy.sh HOST rollback   put back the binary the last deploy replaced
#
# HOST is anything ssh accepts (root@203.0.113.7). Set GOARCH for a non-amd64 host, and YES=1
# to skip the confirmation before the restart.
set -euo pipefail

usage() { sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
fail() { echo "$*" >&2; exit 1; }
[ $# -eq 2 ] || usage
host=$1 version=$2
bin=/usr/local/bin/soar-server
arch=${GOARCH:-amd64}
watch=15 # seconds a new process must stay up

# -n: ssh mustn't read this script's stdin, which the confirmation prompt needs.
remote() { ssh -n -o BatchMode=yes "$host" "$@"; }

# Reports whether soar.service came up on the installed binary and stayed up: one process that
# logged msg=serving itself, runs that binary, and is still the service's process $watch s later.
# A crash loop restarts it under a new PID, so an old process's log can't pass.
started() {
  remote "pid=\$(systemctl show soar.service -p MainPID --value)
    [ \"\$pid\" != 0 ] || exit 1
    for i in \$(seq 20); do
      journalctl _PID=\$pid -q --no-pager | grep -q msg=serving && break
      sleep 1
    done
    journalctl _PID=\$pid -q --no-pager | grep -q msg=serving || exit 1
    [ \"\$(sha256sum < /proc/\$pid/exe)\" = \"\$(sha256sum < $bin)\" ] || exit 1
    sleep $watch
    [ \"\$(systemctl show soar.service -p MainPID --value)\" = \"\$pid\" ] && systemctl is-active --quiet soar.service"
}

# Restarts the service and says whether it came up. A restart systemd reports as failed is
# judged the same way, so it still leads to the rollback below.
restart() {
  remote "systemctl restart soar.service" || true
  started
}

if [ "$version" = rollback ]; then
  remote "test -x $bin.prev" || fail "no $bin.prev on $host to roll back to"
  remote "install -m 755 $bin.prev $bin"
  restart || fail "soar.service didn't stay up after the rollback: check journalctl -u soar.service"
  echo "rolled back; soar.service is serving"
  exit 0
fi

[[ $version =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] || fail "VERSION must be a release tag such as v0.2.6"
remote "test -x $bin" || fail "no $bin on $host: set the server up first (DEPLOY.md)"

# Build at the tag, through the module proxy and checksum database, ignoring this machine's go
# env settings (a GOPRIVATE that skips the proxy, a GOBIN that blocks a cross-compiled install).
# The binary's build info then records the exact version (go version -m).
work=$(mktemp -d)
trap 'chmod -R u+w "$work" 2>/dev/null; rm -rf "$work"' EXIT
: > "$work/goenv"
echo "building soar-server $version for linux/$arch"
(cd "$work" && env GOENV="$work/goenv" GOPATH="$work/gopath" GOBIN='' GOFLAGS=-trimpath \
  GOPROXY=https://proxy.golang.org GOSUMDB=sum.golang.org GOPRIVATE='' GONOPROXY='' GONOSUMDB='' \
  GOOS=linux GOARCH="$arch" CGO_ENABLED=0 \
  go install "github.com/getlantern/soar/cmd/soar-server@$version") || fail "build of $version failed"
built=$(find "$work/gopath/bin" -type f -name soar-server | head -1)
[ -n "$built" ] || fail "the build produced no soar-server binary"
go version -m "$built" | grep -E $'\tmod\t'
sum=$(shasum -a 256 "$built" | cut -d' ' -f1)

echo "staging $bin.$version on $host"
scp -q -o BatchMode=yes "$built" "$host:$bin.$version"
remote "chmod 755 $bin.$version && [ \"\$(sha256sum < $bin.$version | cut -d' ' -f1)\" = $sum ] && $bin.$version -h 2>&1 | grep -q -- -zone" ||
  fail "the staged binary doesn't match the build, or doesn't run on $host"

running=$(remote "sha256sum < $bin | cut -d' ' -f1")
echo "running now: ${running:0:16} (since $(remote "systemctl show soar.service -p ActiveEnterTimestamp --value"))"
echo "new:         ${sum:0:16} ($version)"
if [ "${YES:-}" != 1 ]; then
  read -r -p "Restart soar.service on $host? Live sessions are dropped and clients reconnect. [y/N] " ok || ok=
  case $ok in y | Y | yes) ;; *) echo "staged only; nothing restarted"; exit 0 ;; esac
fi

# Keep the running binary for a rollback, unless it's this same build: redeploying it mustn't
# overwrite the last good one.
if [ "$running" != "$sum" ]; then
  remote "cp -p $bin $bin.prev"
fi
remote "install -m 755 $bin.$version $bin"
echo "restarting; watching the new process for ${watch} s"
if restart; then
  echo "soar.service is serving $version; the previous binary is $bin.prev"
  remote "systemctl status soar.service --no-pager | sed -n '3,7p'"
  exit 0
fi
echo "soar.service didn't stay up on $version; rolling back" >&2
remote "install -m 755 $bin.prev $bin"
restart || fail "the rollback didn't stay up either: check journalctl -u soar.service"
fail "rolled back to the previous binary"
