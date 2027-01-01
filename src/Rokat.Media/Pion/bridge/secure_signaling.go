package main

import (
	"context"
	"crypto/tls"
	"errors"
	"net"
	"net/netip"
	"net/url"
	"strconv"
	"strings"
	"time"

	"github.com/gorilla/websocket"
	rokatnoise "github.com/rokat-project/rokat-contracts/noise"
)

// signalingOrigin maps the websocket origin to the canonical Rokat HTTP origin.
func signalingOrigin(endpoint string, policies ...mediaPolicy) (string, string, error) {
	parsed, err := url.Parse(endpoint)
	if err != nil || parsed.User != nil || parsed.Host == "" || parsed.Path != "/sfu/rtc" ||
		parsed.RawPath != "" || parsed.RawQuery != "" || parsed.ForceQuery || parsed.Fragment != "" ||
		(parsed.Scheme != "ws" && parsed.Scheme != "wss") {
		return "", "", errors.New("invalid Rokat signaling origin")
	}
	scheme, defaultPort := "http", "80"
	if parsed.Scheme == "wss" {
		scheme, defaultPort = "https", "443"
	}
	host := parsed.Hostname()
	policy := selectedPolicy(policies)
	if !policy.lan() {
		host = strings.TrimSuffix(strings.ToLower(host), ".")
	}
	if !policy.allowsHost(host) || strings.Contains(host, "%") {
		return "", "", errors.New("invalid Rokat signaling host")
	}
	if ip, err := netip.ParseAddr(host); err == nil {
		host = ip.String()
	}
	port := parsed.Port()
	if port == "" {
		port = defaultPort
	}
	portNumber, err := strconv.Atoi(port)
	if err != nil || portNumber < 1 || portNumber > 65535 {
		return "", "", errors.New("invalid signaling port")
	}
	port = strconv.Itoa(portNumber)
	authority := host
	if port != defaultPort {
		authority = net.JoinHostPort(host, port)
	} else if strings.Contains(host, ":") {
		authority = "[" + host + "]"
	}
	return scheme + "://" + authority, net.JoinHostPort(host, port), nil
}

// Dial only the checked DNS answers, trying the remaining address families
// when an individual public route is unavailable.
func dialPublicSignaling(ctx context.Context, network, address string, policies ...mediaPolicy) (net.Conn, error) {
	addresses, err := resolvePublicICEAddresses(ctx, network, address, policies...)
	if err != nil {
		return nil, err
	}
	var last error
	for _, endpoint := range addresses {
		attempt, cancel := context.WithTimeout(ctx, 3*time.Second)
		connection, dialErr := (&net.Dialer{}).DialContext(attempt, network, endpoint)
		cancel()
		if dialErr == nil {
			return connection, nil
		}
		last = dialErr
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
	}
	return nil, last
}

func newRokatSignalingDialer(endpoint, instanceID, identityKey string, policies ...mediaPolicy) (*websocket.Dialer, error) {
	origin, address, err := signalingOrigin(endpoint, policies...)
	if err != nil {
		return nil, err
	}
	if instanceID == "" || identityKey == "" {
		return nil, errors.New("a trusted Rokat server identity is required")
	}
	dial := func(ctx context.Context, network, _ string, useTLS bool) (net.Conn, error) {
		conn, dialErr := dialPublicSignaling(ctx, network, address, policies...)
		if dialErr != nil {
			return nil, dialErr
		}
		deadline := time.Now().Add(10 * time.Second)
		if end, ok := ctx.Deadline(); ok && end.Before(deadline) {
			deadline = end
		}
		if deadlineErr := conn.SetDeadline(deadline); deadlineErr != nil {
			_ = conn.Close()
			return nil, deadlineErr
		}
		stop := context.AfterFunc(ctx, func() { _ = conn.Close() })
		defer stop()
		var stream net.Conn = conn
		if useTLS {
			host, _, _ := net.SplitHostPort(address)
			tlsConn := tls.Client(conn, &tls.Config{
				ServerName: host, MinVersion: tls.VersionTLS12, NextProtos: []string{"http/1.1"},
			})
			if handshakeErr := tlsConn.HandshakeContext(ctx); handshakeErr != nil {
				_ = conn.Close()
				return nil, handshakeErr
			}
			stream = tlsConn
		}
		protected, openErr := rokatnoise.OpenClient(stream, origin, instanceID, identityKey)
		if openErr != nil {
			_ = conn.Close()
			return nil, openErr
		}
		if !stop() && ctx.Err() != nil {
			_ = conn.Close()
			return nil, ctx.Err()
		}
		if deadlineErr := protected.SetDeadline(time.Time{}); deadlineErr != nil {
			_ = protected.Close()
			return nil, deadlineErr
		}
		return protected, nil
	}
	return &websocket.Dialer{
		HandshakeTimeout: 15 * time.Second,
		NetDialContext: func(ctx context.Context, network, address string) (net.Conn, error) {
			return dial(ctx, network, address, false)
		},
		NetDialTLSContext: func(ctx context.Context, network, address string) (net.Conn, error) {
			return dial(ctx, network, address, true)
		},
	}, nil
}
