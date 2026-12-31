# Deploying soar-server

A Soar server is one static binary run by systemd. Deploy a **released tag**, built through the Go
module proxy, so the binary on the host says exactly what it is.

Which hosts run Soar, and their zones, aren't kept in this public repo. Ask the Lantern infra team.

## Upgrading a running server

```sh
deploy/deploy.sh root@HOST v0.2.6
```

The script:

1. **Builds** `soar-server` at that tag for linux/amd64 (`CGO_ENABLED=0`, `-trimpath`), through the
   module proxy and checksum database whatever your local `go env` says. The same tag builds the
   same bytes, so you can compare a host's binary with a fresh build.
2. **Stages** it on the host as `/usr/local/bin/soar-server.v0.2.6`. It checks the checksum and that
   the binary runs there. Nothing is restarted yet.
3. **Asks before restarting.** A restart drops live sessions, and clients reconnect within seconds.
   Set `YES=1` to skip the prompt.
4. **Swaps the binary.** The old one is kept as `/usr/local/bin/soar-server.prev`.
5. **Restarts and checks** that `soar.service` came up on the new binary and logged
   `msg=serving`. The same process must still be running 15 s later. If it isn't, the script
   **rolls back** by itself. Redeploying the build already running leaves `.prev` as it was.

To go back to the previous binary later:

```sh
deploy/deploy.sh root@HOST rollback
```

### What's deployed now?

The host has no Go toolchain, so read the binary's build info on your machine:

```sh
scp root@HOST:/usr/local/bin/soar-server /tmp/soar-server && go version -m /tmp/soar-server
```

A deploy from this script shows `mod github.com/getlantern/soar v0.2.6`. A binary built from a local
checkout shows a pseudo-version instead, plus `vcs.modified=true` if the tree was dirty.

## Setting up a new server

1. **Delegate a zone** to the host with an `NS` record (see the README).
2. **Install the binary.** The script upgrades an installed server, so the first install is by
   hand. Leave `GOBIN` unset: Go won't install a cross-compiled binary into it.

   ```sh
   GOOS=linux GOARCH=amd64 CGO_ENABLED=0 GOFLAGS=-trimpath \
     go install github.com/getlantern/soar/cmd/soar-server@VERSION
   scp "$(go env GOPATH)/bin/linux_amd64/soar-server" root@HOST:/usr/local/bin/soar-server
   ```

3. **Create the key.** It stays on the host:

   ```sh
   install -d -m 700 /etc/soar
   (umask 077; soar-server keygen | awk '$1 == "private" { print $2 }' > /etc/soar/key)
   soar-server pubkey /etc/soar/key    # ship this public key with clients
   ```

4. **Install the unit:**

   ```sh
   # copy deploy/soar.service to /etc/systemd/system/soar.service,
   # replacing ZONE and ADDR (the host's public IP), then:
   systemctl daemon-reload && systemctl enable --now soar.service
   journalctl -u soar.service -n 5    # expect msg=serving
   ```

The unit runs the server as an unprivileged dynamic user. Its only capability is binding port 53,
and the key is passed in as a systemd credential, which needs systemd 247 or later (Ubuntu 22.04 and
up, Debian 12).

## After a deploy

- **Memory:** check `systemctl status soar.service` over the next hours. RSS should level off
  once clients have reconnected. If it keeps growing, that's a leak.
- **CPU:** under real traffic the server can use most of one vCPU. A server that runs out of CPU
  drops DNS queries, and clients see that as Soar failing, so size the host with headroom.
- **Field results:** watch Soar's outcomes in kindling's telemetry, by country.
- **Server-only changes** reach users only through a deploy. Client changes reach them through a
  client release.
