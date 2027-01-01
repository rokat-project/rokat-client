//go:build rokat_mediabot && linux && amd64 && cgo

package main

// MediaBot always needs both ABIs. Share the Go runtime and its process-wide signal handlers.
import _ "github.com/rokat-project/rokat-contracts/noise/abi"
