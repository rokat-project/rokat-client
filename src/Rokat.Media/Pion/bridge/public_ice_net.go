package main

import (
	"context"
	"errors"
	"net"
	"strconv"
	"strings"
	"time"

	"github.com/pion/transport/v5/stdnet"
)

// publicICENet resolves ICE endpoints once and returns only validated addresses.
// The original hostname remains in the ICE URL for TLS certificate verification.
type publicICENet struct {
	*stdnet.Net
	policy mediaPolicy
}

func newPublicICENet(policies ...mediaPolicy) (*publicICENet, error) {
	network, err := stdnet.NewNet()
	if err != nil {
		return nil, err
	}
	return &publicICENet{Net: network, policy: selectedPolicy(policies)}, nil
}

func resolvePublicICEAddress(network, address string, policies ...mediaPolicy) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	return resolvePublicICEAddressContext(ctx, network, address, policies...)
}

func validPublicICEHost(host string) bool {
	host = strings.TrimSuffix(strings.ToLower(host), ".")
	if ip := net.ParseIP(host); ip != nil {
		return allowDirectFilePeerIP(ip)
	}
	if len(host) > 253 || !strings.Contains(host, ".") || host == "home.arpa" {
		return false
	}
	for _, suffix := range []string{".localhost", ".local", ".lan", ".internal", ".home", ".home.arpa", ".localdomain"} {
		if strings.HasSuffix(host, suffix) {
			return false
		}
	}
	for _, label := range strings.Split(host, ".") {
		if len(label) == 0 || len(label) > 63 || label[0] == '-' || label[len(label)-1] == '-' {
			return false
		}
		for _, char := range label {
			if !(char >= 'a' && char <= 'z') && !(char >= '0' && char <= '9') && char != '-' {
				return false
			}
		}
	}
	return true
}

func resolvePublicICEAddressContext(ctx context.Context, network, address string, policies ...mediaPolicy) (string, error) {
	addresses, err := resolvePublicICEAddresses(ctx, network, address, policies...)
	if err != nil {
		return "", err
	}
	return addresses[0], nil
}

// Every DNS answer is checked before any address is returned for dialing.
func resolvePublicICEAddresses(ctx context.Context, network, address string, policies ...mediaPolicy) ([]string, error) {
	policy := selectedPolicy(policies)
	host, port, err := net.SplitHostPort(address)
	if err != nil || !policy.allowsHost(host) {
		return nil, errors.New("invalid or non-public ICE endpoint")
	}
	portNumber, portErr := strconv.Atoi(port)
	if portErr != nil || portNumber < 1 || portNumber > 65535 {
		return nil, errors.New("invalid ICE port")
	}
	host = strings.TrimSuffix(strings.ToLower(host), ".")
	var addresses []net.IPAddr
	if ip := net.ParseIP(host); ip != nil {
		addresses = []net.IPAddr{{IP: ip}}
	} else {
		addresses, err = net.DefaultResolver.LookupIPAddr(ctx, host)
		if err != nil {
			return nil, err
		}
	}
	var ipv4, ipv6 []string
	for _, candidate := range addresses {
		if candidate.Zone != "" || !policy.allowsEndpoint(candidate.IP) {
			return nil, errors.New("ICE endpoint is not public")
		}
		isIPv4 := candidate.IP.To4() != nil
		if (strings.HasSuffix(network, "4") && !isIPv4) || (strings.HasSuffix(network, "6") && isIPv4) {
			continue
		}
		endpoint := net.JoinHostPort(candidate.IP.String(), port)
		if isIPv4 {
			ipv4 = append(ipv4, endpoint)
		} else {
			ipv6 = append(ipv6, endpoint)
		}
	}
	endpoints := append(ipv4, ipv6...)
	if len(endpoints) == 0 {
		return nil, errors.New("ICE endpoint has no address in the requested family")
	}
	return endpoints, nil
}

func (n *publicICENet) ResolveUDPAddr(network, address string) (*net.UDPAddr, error) {
	resolved, err := resolvePublicICEAddress(network, address, n.policy)
	if err != nil {
		return nil, err
	}
	return n.Net.ResolveUDPAddr(network, resolved)
}

func (n *publicICENet) ResolveTCPAddr(network, address string) (*net.TCPAddr, error) {
	resolved, err := resolvePublicICEAddress(network, address, n.policy)
	if err != nil {
		return nil, err
	}
	return n.Net.ResolveTCPAddr(network, resolved)
}
