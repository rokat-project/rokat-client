package main

import (
	"net"
	"strings"
)

// sanitizePublicCandidate omits private host routes and masks related local
// addresses. Gathering can still use the local interface for STUN and TURN.
func sanitizePublicCandidate(candidate string, policies ...mediaPolicy) (string, bool) {
	policy := selectedPolicy(policies)
	parts := strings.Fields(candidate)
	if len(parts) < 8 || !(strings.HasPrefix(parts[0], "candidate:") ||
		strings.HasPrefix(parts[0], "a=candidate:")) || parts[6] != "typ" ||
		!policy.allowsLocal(net.ParseIP(parts[4])) {
		return "", false
	}
	for index := 8; index+1 < len(parts); index += 2 {
		if parts[index] == "raddr" && !policy.allowsLocal(net.ParseIP(parts[index+1])) {
			if strings.Contains(parts[index+1], ":") {
				parts[index+1] = "::"
			} else {
				parts[index+1] = "0.0.0.0"
			}
		}
		if parts[index] == "rport" && index >= 10 && parts[index-2] == "raddr" &&
			(parts[index-1] == "0.0.0.0" || parts[index-1] == "::") {
			parts[index+1] = "0"
		}
	}
	return strings.Join(parts, " "), true
}

func sanitizePublicSDP(sdp string, policies ...mediaPolicy) string {
	lines := strings.Split(sdp, "\n")
	result := make([]string, 0, len(lines))
	for _, raw := range lines {
		line := strings.TrimSuffix(raw, "\r")
		if strings.HasPrefix(line, "a=remote-candidates:") {
			continue
		}
		if strings.HasPrefix(line, "a=candidate:") {
			candidate, ok := sanitizePublicCandidate(line, policies...)
			if !ok {
				continue
			}
			line = candidate
		}
		result = append(result, line)
	}
	return strings.Join(result, "\r\n")
}
