module rokat.local/pion-desktop-bridge

go 1.26.0

require (
	github.com/gorilla/websocket v1.5.4-0.20250319132907-e064f32e3674
	github.com/pion/ice/v4 v4.4.10
	github.com/pion/interceptor v0.1.53
	github.com/pion/rtcp v1.2.21
	github.com/pion/rtp v1.10.6
	github.com/pion/sctp v1.12.3
	github.com/pion/sdp/v3 v3.0.20
	github.com/pion/transport/v5 v5.1.7
	github.com/pion/webrtc/v4 v4.2.30
	github.com/rokat-project/rokat-contracts/noise v0.0.0
)

require (
	github.com/flynn/noise v1.1.0 // indirect
	github.com/google/uuid v1.6.0 // indirect
	github.com/pion/datachannel v1.6.4 // indirect
	github.com/pion/dtls/v3 v3.1.16 // indirect
	github.com/pion/logging v0.2.4 // indirect
	github.com/pion/mdns/v2 v2.2.2 // indirect
	github.com/pion/randutil v0.1.0 // indirect
	github.com/pion/srtp/v3 v3.1.3 // indirect
	github.com/pion/stun/v4 v4.0.1 // indirect
	github.com/pion/turn/v5 v5.1.4 // indirect
	github.com/wlynxg/anet v0.0.5 // indirect
	go.yaml.in/yaml/v3 v3.0.6 // indirect
	golang.org/x/crypto v0.62.0 // indirect
	golang.org/x/net v0.65.0 // indirect
	golang.org/x/sys v0.51.0 // indirect
	golang.org/x/time v0.16.0 // indirect
)

replace github.com/rokat-project/rokat-contracts/noise => ../../../../../rokat-contracts/src/Rokat.Contracts/Native/Noise
