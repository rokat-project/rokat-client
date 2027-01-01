package main

/*
#include <stdint.h>
*/
import "C"

import (
	"encoding/json"
	"errors"
	"net"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/pion/ice/v4"
	"github.com/pion/interceptor"
	"github.com/pion/sctp"
	"github.com/pion/webrtc/v4"
)

const (
	directFileLabel      = "rokat-direct-file-v1"
	directFileMaxFrame   = 64 << 10
	directFileQueueLimit = 4
	// Leave room for the JSON envelope and the encoded signal in MaxSignalCharacters.
	directFileMaxBundledSDP = 6 << 10
	directFileGatherWindow  = 25 * time.Millisecond
)

type directFileEvent struct {
	Kind      string `json:"kind"`
	Type      string `json:"type,omitempty"`
	Value     int    `json:"value,omitempty"`
	SDP       string `json:"sdp,omitempty"`
	Candidate string `json:"candidate,omitempty"`
	Mid       string `json:"mid,omitempty"`
	Error     string `json:"error,omitempty"`
	Local     string `json:"local,omitempty"`
	Remote    string `json:"remote,omitempty"`
}

type directFileSession struct {
	policy          mediaPolicy
	peer            *webrtc.PeerConnection
	signalMu        sync.Mutex
	descriptionSent chan struct{}
	announcedSDP    string // Published to the candidate callback by closing descriptionSent.
	eventMu         sync.Mutex
	receiveMu       sync.Mutex
	events          chan directFileEvent
	messages        chan []byte
	channelClosed   chan struct{}
	channel         atomic.Pointer[webrtc.DataChannel]
	pairWatch       sync.Once
	closed          chan struct{}
	close           sync.Once
	pendingEvent    []byte
	pendingMessage  []byte
	terminal        atomic.Pointer[directFileEvent]
}

var directFileSessions sync.Map
var directFileNext atomic.Int64

func enqueueFileEvent(s *directFileSession, e directFileEvent) {
	select {
	case s.events <- e:
	default:
		failure := directFileEvent{Kind: "error", Error: "file signaling queue full"}
		s.terminal.Store(&failure)
	}
}

// Reject non-public peers before ICE can nominate a peer-reflexive address
// which was absent from the filtered SDP. The managed session also checks
// the selected pair and the TURN endpoint.
var directFileExcludedPrefixes = [...]netip.Prefix{
	netip.MustParsePrefix("0.0.0.0/8"),
	netip.MustParsePrefix("100.64.0.0/10"),
	netip.MustParsePrefix("192.0.0.0/24"),
	netip.MustParsePrefix("192.0.2.0/24"),
	netip.MustParsePrefix("192.88.99.0/24"),
	netip.MustParsePrefix("198.18.0.0/15"),
	netip.MustParsePrefix("198.51.100.0/24"),
	netip.MustParsePrefix("203.0.113.0/24"),
	netip.MustParsePrefix("240.0.0.0/4"),
	netip.MustParsePrefix("2001::/23"),
	netip.MustParsePrefix("2001:db8::/32"),
	netip.MustParsePrefix("2002::/16"),
	netip.MustParsePrefix("3fff::/20"),
}

var directFileGlobalIPv6 = netip.MustParsePrefix("2000::/3")

func allowDirectFilePeerIP(ip net.IP) bool {
	addr, ok := netip.AddrFromSlice(ip)
	if !ok {
		return false
	}
	addr = addr.Unmap()
	if !addr.IsGlobalUnicast() || addr.IsPrivate() || (addr.Is6() && !directFileGlobalIPv6.Contains(addr)) {
		return false
	}
	for _, prefix := range directFileExcludedPrefixes {
		if prefix.Contains(addr) {
			return false
		}
	}
	return true
}

// Pion also applies its local filter when binding STUN and TURN sockets. Keep
// those source interfaces available, even behind address translation. In the
// other address family only valid host candidates can ever produce a route.
func directFileLocalFilter(servers []webrtc.ICEServer, policies ...mediaPolicy) func(net.IP) bool {
	policy := selectedPolicy(policies)
	if policy.lan() && len(policy.networks) > 0 {
		return policy.allowsLocal
	}
	var ipv4, ipv6 bool
	for _, server := range servers {
		for _, raw := range server.URLs {
			// The managed bridge passes stun:ip:port or turn:ip:port?transport=udp.
			_, address, _ := strings.Cut(raw, ":")
			endpoint, _, _ := strings.Cut(address, "?")
			host, err := netip.ParseAddrPort(endpoint)
			if err != nil {
				// Preserve both families for endpoints resolved by Pion.
				return net.IP.IsGlobalUnicast
			}
			if host.Addr().Unmap().Is4() {
				ipv4 = true
			} else {
				ipv6 = true
			}
		}
	}
	return func(ip net.IP) bool {
		is4 := ip.To4() != nil
		if (is4 && ipv4) || (!is4 && ipv6) {
			return ip.IsGlobalUnicast()
		}
		return allowDirectFilePeerIP(ip)
	}
}

func fileAPI(servers []webrtc.ICEServer, policies ...mediaPolicy) (*webrtc.API, error) {
	media := &webrtc.MediaEngine{}
	registry := &interceptor.Registry{}
	if err := webrtc.RegisterDefaultInterceptors(media, registry); err != nil {
		return nil, err
	}
	settings, err := fileTransportSettings(servers, policies...)
	if err != nil {
		return nil, err
	}
	return webrtc.NewAPI(webrtc.WithMediaEngine(media), webrtc.WithInterceptorRegistry(registry),
		webrtc.WithSettingEngine(settings)), nil
}

func fileTransportSettings(servers []webrtc.ICEServer, policies ...mediaPolicy) (webrtc.SettingEngine, error) {
	var settings webrtc.SettingEngine
	if err := enableICERenomination(&settings); err != nil {
		return settings, err
	}
	policy := selectedPolicy(policies)
	network, err := newPublicICENet(policy)
	if err != nil {
		return settings, err
	}
	settings.SetNet(network)
	settings.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	settings.SetSCTPMaxMessageSize(directFileMaxFrame)
	settings.SetIPFilter(directFileLocalFilter(servers, policy))
	settings.SetRemoteIPFilter(policy.allowsPeer)
	return settings, nil
}

func configureFileChannel(s *directFileSession, dc *webrtc.DataChannel) {
	if dc.Label() != directFileLabel || !dc.Ordered() || dc.MaxPacketLifeTime() != nil || dc.MaxRetransmits() != nil {
		_ = dc.Close()
		enqueueFileEvent(s, directFileEvent{Kind: "error", Error: "invalid direct-file channel"})
		return
	}
	dc.SetBufferedAmountLowThreshold(64 << 10)
	if !s.channel.CompareAndSwap(nil, dc) {
		_ = dc.Close()
		return
	}
	s.pairWatch.Do(func() {
		s.peer.SCTP().Transport().ICETransport().OnSelectedCandidatePairChange(func(pair *webrtc.ICECandidatePair) {
			if pair == nil || pair.Local == nil || pair.Remote == nil {
				enqueueFileEvent(s, directFileEvent{Kind: "error", Error: "Pion selected ICE route is unavailable"})
				return
			}
			enqueueFileEvent(s, directFileEvent{Kind: "pair", Local: pair.Local.ToJSON().Candidate, Remote: pair.Remote.ToJSON().Candidate})
		})
	})
	enqueueFileEvent(s, directFileEvent{Kind: "created"})
	dc.OnOpen(func() { enqueueFileEvent(s, directFileEvent{Kind: "ready", Value: 1}) })
	dc.OnClose(func() { close(s.channelClosed); enqueueFileEvent(s, directFileEvent{Kind: "closed"}) })
	dc.OnMessage(func(m webrtc.DataChannelMessage) {
		if m.IsString || len(m.Data) == 0 || len(m.Data) > directFileMaxFrame {
			enqueueFileEvent(s, directFileEvent{Kind: "error", Error: "invalid direct-file frame size or type"})
			return
		}
		frame := append([]byte(nil), m.Data...)
		select {
		case s.messages <- frame:
		case <-s.closed:
		}
	})
	dc.OnError(func(err error) {
		// Pion closes the association with an SCTP user abort. Its OnClose
		// still signals EOF, which the file protocol checks against its receipt.
		if !errors.Is(err, sctp.ErrUserInitiatedAbort) {
			enqueueFileEvent(s, directFileEvent{Kind: "error", Error: err.Error()})
		}
	})
	dc.OnBufferedAmountLow(func() { enqueueFileEvent(s, directFileEvent{Kind: "buffered"}) })
}

type directFileRequest struct {
	ICEServers    []webrtc.ICEServer `json:"iceServers"`
	LanServerHost string             `json:"lanServerHost"`
}

// decodeDirectFileRequest accepts only the current native bridge request envelope.
func decodeDirectFileRequest(raw []byte) (directFileRequest, bool) {
	var request directFileRequest
	if err := json.Unmarshal(raw, &request); err != nil || len(request.ICEServers) == 0 || len(request.ICEServers) > 9 {
		return directFileRequest{}, false
	}
	return request, true
}

//export pion_file_create
func pion_file_create(config *C.char, accept C.int32_t) C.int64_t {
	if config == nil {
		return -1
	}
	request, ok := decodeDirectFileRequest([]byte(C.GoString(config)))
	if !ok {
		return -1
	}
	servers := request.ICEServers
	policy, err := newMediaPolicy(request.LanServerHost, true)
	if err != nil {
		return -1
	}
	if _, err = buildICEConfiguration(roomGreeting{ICEServers: servers}, policy); err != nil {
		return -1
	}
	api, err := fileAPI(servers, policy)
	if err != nil {
		return -2
	}
	pc, err := api.NewPeerConnection(webrtc.Configuration{ICEServers: servers})
	if err != nil {
		return -3
	}
	s := &directFileSession{peer: pc, policy: policy, descriptionSent: make(chan struct{}),
		events: make(chan directFileEvent, 128), messages: make(chan []byte, directFileQueueLimit),
		channelClosed: make(chan struct{}), closed: make(chan struct{})}
	pc.OnICECandidate(func(c *webrtc.ICECandidate) {
		if c == nil {
			return
		}
		candidate := c.ToJSON()
		sanitized, ok := sanitizePublicCandidate(candidate.Candidate, s.policy)
		if !ok {
			return
		}
		candidate.Candidate = sanitized
		s.sendLocalCandidate(candidate)
	})
	pc.OnICEConnectionStateChange(func(state webrtc.ICEConnectionState) {
		enqueueFileEvent(s, directFileEvent{Kind: "state", Value: int(state)})
		if state == webrtc.ICEConnectionStateConnected || state == webrtc.ICEConnectionStateCompleted {
			if pair, err := pc.SCTP().Transport().ICETransport().GetSelectedCandidatePair(); err == nil && pair != nil {
				enqueueFileEvent(s, directFileEvent{Kind: "pair", Local: pair.Local.ToJSON().Candidate, Remote: pair.Remote.ToJSON().Candidate})
			}
		}
	})
	pc.OnDataChannel(func(dc *webrtc.DataChannel) {
		if accept != 0 {
			configureFileChannel(s, dc)
		} else {
			_ = dc.Close()
		}
	})
	id := directFileNext.Add(1)
	if id <= 0 {
		_ = pc.Close()
		return -4
	}
	directFileSessions.Store(id, s)
	return C.int64_t(id)
}
func valueString(s *string) string {
	if s == nil {
		return ""
	}
	return *s
}

func (s *directFileSession) sendLocalCandidate(candidate webrtc.ICECandidateInit) {
	select {
	case <-s.descriptionSent:
		if !strings.Contains(s.announcedSDP, "\r\na="+candidate.Candidate+"\r\n") {
			enqueueFileEvent(s, directFileEvent{Kind: "candidate", Candidate: candidate.Candidate, Mid: valueString(candidate.SDPMid)})
		}
	case <-s.closed:
	}
}

func (s *directFileSession) sendLocalDescription(description webrtc.SessionDescription) error {
	s.signalMu.Lock()
	defer s.signalMu.Unlock()
	select {
	case <-s.descriptionSent:
		return errors.New("the file connection already sent a local description")
	default:
	}
	if err := s.peer.SetLocalDescription(description); err != nil {
		return err
	}
	// Give the peer the first routes together, before separate signal requests
	// can be throttled. Do not wait for slow STUN or TURN gathering to finish.
	select {
	case <-s.closed:
		return errors.New("file connection closed during ICE gathering")
	case <-time.After(directFileGatherWindow):
	}
	if local := s.peer.LocalDescription(); local != nil && len(local.SDP) > 0 && len(local.SDP) <= directFileMaxBundledSDP {
		description = *local
	}
	description.SDP = sanitizePublicSDP(description.SDP, s.policy)
	s.announcedSDP = description.SDP
	enqueueFileEvent(s, directFileEvent{Kind: "description", Type: description.Type.String(), SDP: description.SDP})
	close(s.descriptionSent)
	return nil
}

//export pion_file_offer
func pion_file_offer(handle C.int64_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil {
		return -1
	}
	dc, err := s.peer.CreateDataChannel(directFileLabel, nil)
	if err != nil {
		return -2
	}
	configureFileChannel(s, dc)
	offer, err := s.peer.CreateOffer(nil)
	if err != nil {
		return -3
	}
	if err = s.sendLocalDescription(offer); err != nil {
		return -4
	}
	return 0
}

//export pion_file_set_remote_description
func pion_file_set_remote_description(handle C.int64_t, kind *C.char, value *C.char) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || kind == nil || value == nil {
		return -1
	}
	t := webrtc.SDPTypeOffer
	if C.GoString(kind) == "answer" {
		t = webrtc.SDPTypeAnswer
	} else if C.GoString(kind) != "offer" {
		return -2
	}
	if err := s.peer.SetRemoteDescription(webrtc.SessionDescription{Type: t, SDP: C.GoString(value)}); err != nil {
		enqueueFileEvent(s, directFileEvent{Kind: "error", Error: err.Error()})
		return -3
	}
	if t == webrtc.SDPTypeOffer {
		a, err := s.peer.CreateAnswer(nil)
		if err != nil {
			return -4
		}
		if err = s.sendLocalDescription(a); err != nil {
			return -5
		}
	}
	return 0
}

//export pion_file_candidate
func pion_file_candidate(handle C.int64_t, candidate *C.char, mid *C.char) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || candidate == nil {
		return -1
	}
	m := C.GoString(mid)
	var midValue *string
	if m != "" {
		midValue = &m
	}
	if err := s.peer.AddICECandidate(webrtc.ICECandidateInit{Candidate: C.GoString(candidate), SDPMid: midValue}); err != nil {
		return -2
	}
	return 0
}

//export pion_file_next_event
func pion_file_next_event(handle C.int64_t, buffer *C.uint8_t, capacity C.int32_t, timeout C.int32_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || capacity < 0 || timeout < 0 || (capacity > 0 && buffer == nil) {
		return -1
	}
	s.eventMu.Lock()
	defer s.eventMu.Unlock()
	if s.pendingEvent == nil {
		if failed := s.terminal.Swap(nil); failed != nil {
			s.pendingEvent, _ = json.Marshal(failed)
		}
	}
	if s.pendingEvent == nil {
		timer := time.NewTimer(time.Duration(timeout) * time.Millisecond)
		defer timer.Stop()
		select {
		case e := <-s.events:
			s.pendingEvent, _ = json.Marshal(e)
		case <-timer.C:
			return 0
		case <-s.closed:
			return -1
		}
	}
	if len(s.pendingEvent) > int(capacity) {
		return -2
	}
	copy(unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(capacity)), s.pendingEvent)
	n := len(s.pendingEvent)
	s.pendingEvent = nil
	return C.int32_t(n)
}

//export pion_file_send
func pion_file_send(handle C.int64_t, data *C.uint8_t, length C.int32_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || data == nil || length <= 0 || length > directFileMaxFrame {
		return -1
	}
	dc := s.channel.Load()
	if dc == nil || dc.ReadyState() != webrtc.DataChannelStateOpen {
		return -2
	}
	if dc.BufferedAmount()+uint64(length) > 128<<10 {
		return 1
	}
	if err := dc.Send(unsafe.Slice((*byte)(unsafe.Pointer(data)), int(length))); err != nil {
		return -3
	}
	return 0
}

//export pion_file_buffered
func pion_file_buffered(handle C.int64_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil {
		return -1
	}
	dc := s.channel.Load()
	if dc == nil {
		return 0
	}
	return C.int32_t(dc.BufferedAmount())
}

//export pion_file_receive
func pion_file_receive(handle C.int64_t, buffer *C.uint8_t, capacity C.int32_t, timeout C.int32_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || capacity < 0 || capacity > directFileMaxFrame || timeout < 0 {
		return -1
	}
	s.receiveMu.Lock()
	defer s.receiveMu.Unlock()
	if s.pendingMessage == nil {
		timer := time.NewTimer(time.Duration(timeout) * time.Millisecond)
		defer timer.Stop()
		select {
		case msg := <-s.messages:
			s.pendingMessage = msg
		case <-s.channelClosed:
			select {
			case msg := <-s.messages:
				s.pendingMessage = msg
			default:
				return -1
			}
		case <-timer.C:
			return 0
		case <-s.closed:
			return -1
		}
	}
	if len(s.pendingMessage) > int(capacity) {
		return -2
	}
	copy(unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(capacity)), s.pendingMessage)
	n := len(s.pendingMessage)
	s.pendingMessage = nil
	return C.int32_t(n)
}

//export pion_file_selected_pair
func pion_file_selected_pair(handle C.int64_t, buffer *C.uint8_t, capacity C.int32_t) C.int32_t {
	s := getFileSession(int64(handle))
	if s == nil || capacity < 0 || (capacity > 0 && buffer == nil) {
		return -1
	}
	sctp := s.peer.SCTP()
	if sctp == nil || sctp.Transport() == nil {
		return 0
	}
	transport := sctp.Transport().ICETransport()
	pair, err := transport.GetSelectedCandidatePair()
	if err != nil || pair == nil || pair.Local == nil || pair.Remote == nil {
		return 0
	}
	value, err := json.Marshal(struct {
		Local  string `json:"local"`
		Remote string `json:"remote"`
	}{pair.Local.ToJSON().Candidate, pair.Remote.ToJSON().Candidate})
	if err != nil || len(value) > int(capacity) {
		return -2
	}
	copy(unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(capacity)), value)
	return C.int32_t(len(value))
}
func getFileSession(id int64) *directFileSession {
	v, ok := directFileSessions.Load(id)
	if !ok {
		return nil
	}
	return v.(*directFileSession)
}

//export pion_file_close
func pion_file_close(handle C.int64_t) C.int32_t {
	v, ok := directFileSessions.LoadAndDelete(int64(handle))
	if !ok {
		return 0
	}
	s := v.(*directFileSession)
	s.close.Do(func() { close(s.closed); _ = s.peer.Close() })
	return 0
}
