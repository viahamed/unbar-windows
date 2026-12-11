module github.com/viahamed/unbar-windows/core

go 1.26.0

require (
	github.com/getlantern/soar v0.2.6
	golang.org/x/sys v0.49.0
)

require (
	golang.org/x/crypto v0.52.0 // indirect
	golang.org/x/mobile v0.0.0-20261011034528-197770444867 // indirect
	golang.org/x/mod v0.42.0 // indirect
	golang.org/x/sync v0.24.0 // indirect
	golang.org/x/tools v0.52.0 // indirect
)

tool (
	golang.org/x/mobile/cmd/gobind
	golang.org/x/mobile/cmd/gomobile
)

replace github.com/getlantern/soar => ../third_party/soar
