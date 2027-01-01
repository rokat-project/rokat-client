package main

import (
	"encoding/binary"
	"errors"
	"net"
	"net/netip"
)

var privateLANPrefixes = [...]netip.Prefix{
	netip.MustParsePrefix("10.0.0.0/8"),
	netip.MustParsePrefix("172.16.0.0/12"),
	netip.MustParsePrefix("192.168.0.0/16"),
}

// A debug process is restricted to a single explicitly configured RFC1918
// subnet. Empty means production; an invalid nonempty setting allows no peers.
func parseLANDebugCIDR(value string) (netip.Prefix, bool) {
	prefix, err := netip.ParsePrefix(value)
	if err != nil || !prefix.Addr().Is4() || prefix.Bits() < 8 || prefix.Bits() > 30 ||
		prefix != prefix.Masked() || prefix.String() != value {
		return netip.Prefix{}, false
	}
	for _, private := range privateLANPrefixes {
		if private.Bits() <= prefix.Bits() && private.Contains(prefix.Addr()) {
			return prefix, true
		}
	}
	return netip.Prefix{}, false
}

func lanDebugAllows(raw string, ip net.IP) bool {
	prefix, valid := parseLANDebugCIDR(raw)
	address, ok := netip.AddrFromSlice(ip)
	if !valid || !ok {
		return false
	}
	address = address.Unmap()
	if !address.Is4() || !prefix.Contains(address) {
		return false
	}
	// Reject the subnet's own network and broadcast addresses.
	bits := uint32(1) << (32 - prefix.Bits())
	baseBytes, addrBytes := prefix.Addr().As4(), address.As4()
	host := binary.BigEndian.Uint32(addrBytes[:]) - binary.BigEndian.Uint32(baseBytes[:])
	return host != 0 && host != bits-1
}

// The verified app origin supplies the exact LAN service host; only matching
// active local interfaces can expand candidate scope. No process-wide switch.
type mediaPolicy struct {
	host     netip.Addr
	networks []netip.Prefix
	direct   bool
}

func selectedPolicy(policies []mediaPolicy) mediaPolicy {
	if len(policies) > 0 {
		return policies[0]
	}
	return mediaPolicy{}
}
func rawPrivateAddress(ip netip.Addr) bool {
	if !ip.Is4() {
		return false
	}
	for _, prefix := range privateLANPrefixes {
		if lanDebugAllows(prefix.String(), net.IP(ip.AsSlice())) {
			return true
		}
	}
	return false
}
func newMediaPolicy(host string, direct bool) (mediaPolicy, error) {
	if host == "" {
		return mediaPolicy{}, nil
	}
	ip, err := netip.ParseAddr(host)
	if err != nil || !rawPrivateAddress(ip) || ip.String() != host {
		return mediaPolicy{}, errors.New("invalid LAN server host")
	}
	result := mediaPolicy{host: ip, direct: direct}
	interfaces, err := net.Interfaces()
	if err != nil {
		return result, nil
	}
	for _, iface := range interfaces {
		if iface.Flags&net.FlagUp == 0 {
			continue
		}
		addresses, err := iface.Addrs()
		if err != nil {
			continue
		}
		for _, raw := range addresses {
			prefix, err := netip.ParsePrefix(raw.String())
			if err != nil || !rawPrivateAddress(prefix.Addr()) {
				continue
			}
			prefix = prefix.Masked()
			if lanDebugAllows(prefix.String(), net.IP(ip.AsSlice())) {
				result.networks = append(result.networks, prefix)
			}
		}
	}
	return result, nil
}
func (p mediaPolicy) lan() bool { return p.host.IsValid() }
func (p mediaPolicy) allowsEndpoint(ip net.IP) bool {
	if !p.lan() {
		return allowDirectFilePeerIP(ip)
	}
	candidate, ok := netip.AddrFromSlice(ip)
	return ok && candidate.Unmap() == p.host
}
func (p mediaPolicy) allowsHost(host string) bool {
	if !p.lan() {
		return validPublicICEHost(host)
	}
	candidate, err := netip.ParseAddr(host)
	return err == nil && candidate == p.host && host == candidate.String()
}
func (p mediaPolicy) allowsLocal(ip net.IP) bool {
	if !p.lan() {
		return allowDirectFilePeerIP(ip)
	}
	candidate, ok := netip.AddrFromSlice(ip)
	if !ok || !rawPrivateAddress(candidate.Unmap()) {
		return false
	}
	if p.allowsEndpoint(ip) {
		return true
	}
	for _, prefix := range p.networks {
		if lanDebugAllows(prefix.String(), ip) {
			return true
		}
	}
	return false
}
func (p mediaPolicy) allowsPeer(ip net.IP) bool {
	if !p.lan() || !p.direct {
		return p.allowsEndpoint(ip)
	}
	return p.allowsLocal(ip)
}
