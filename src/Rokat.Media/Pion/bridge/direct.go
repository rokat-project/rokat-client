package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/pion/transport/v5"
	"github.com/pion/webrtc/v4"
)

const directControlLabel = "rokat-call-control"

// Allow direct checks before advertising TURN on initial setup. With signaling
// and the next ICE check this keeps the initial fallback close to two seconds.
const initialDirectWindow = 1800 * time.Millisecond

type directConnectRequest struct {
	LanServerHost string             `json:"lanServerHost"`
	PeerID        string             `json:"peerId"`
	RemoteOffer   string             `json:"remoteOffer,omitempty"`
	ICEServers    []webrtc.ICEServer `json:"iceServers,omitempty"`
}

type directRestartRequest struct {
	Operation   string             `json:"operation"`
	Description string             `json:"description,omitempty"`
	ICEServers  []webrtc.ICEServer `json:"iceServers,omitempty"`
}

// directCallState owns call signaling roles, the SCTP channel and the last reported ICE route.
type directCallState struct {
	peerID               string
	initiator            bool
	channel              atomic.Pointer[webrtc.DataChannel]
	opened               chan struct{}
	incoming             chan []byte
	routeWake            chan struct{}
	tracks               [3]*directTrack
	epoch                uint64
	restartBusy          atomic.Bool
	restartAwaitingApply atomic.Bool
	restartAwaitingICE   atomic.Bool
	restartSawChecking   atomic.Bool
	localICETrickle      atomic.Bool
	iceCallbackMu        sync.Mutex
	localICECallbacks    sync.WaitGroup
	initialICECancel     context.CancelFunc
	initialICEWorkers    sync.WaitGroup
	routeMu              sync.Mutex
	route                byte
}

type directControl struct {
	Type              string `json:"type"`
	Source            string `json:"source"`
	Enabled           bool   `json:"enabled"`
	Codec             string `json:"codec,omitempty"`
	Slot              *int   `json:"slot,omitempty"`
	Width             *int   `json:"width,omitempty"`
	Height            *int   `json:"height,omitempty"`
	FramesPerSecond   *int   `json:"framesPerSecond,omitempty"`
	TargetBitrateKbps *int   `json:"targetBitrateKbps,omitempty"`
}

type directTrack struct {
	Slot              int    `json:"slot"`
	Identity          string `json:"identity"`
	Source            string `json:"source"`
	Codec             string `json:"codec,omitempty"`
	Epoch             uint64 `json:"epoch"`
	Width             *int   `json:"width,omitempty"`
	Height            *int   `json:"height,omitempty"`
	FramesPerSecond   *int   `json:"framesPerSecond,omitempty"`
	TargetBitrateKbps *int   `json:"targetBitrateKbps,omitempty"`
}

func connectDirect(ctx context.Context, cancel context.CancelFunc, request directConnectRequest,
	inputs <-chan inputFrame, iceCandidates <-chan inputFrame, controls chan<- outputFrame,
	mediaFrames chan<- outputFrame) (*bridge, error) {
	return connectDirectOnNetwork(ctx, cancel, request, inputs, iceCandidates, controls, mediaFrames, nil)
}

func connectDirectOnNetwork(ctx context.Context, cancel context.CancelFunc, request directConnectRequest,
	inputs <-chan inputFrame, iceCandidates <-chan inputFrame, controls chan<- outputFrame,
	mediaFrames chan<- outputFrame, network transport.Net) (*bridge, error) {
	if request.PeerID == "" || len(request.PeerID) > 128 || len(request.ICEServers) == 0 {
		return nil, errors.New("invalid direct-call configuration")
	}
	policy, err := newMediaPolicy(request.LanServerHost, true)
	if err != nil {
		return nil, err
	}
	config, err := buildICEConfiguration(roomGreeting{ICEServers: request.ICEServers}, policy)
	if err != nil {
		return nil, err
	}
	bandwidth := &screenBandwidth{direct: true}
	b := &bridge{
		policy: policy,
		ctx:    ctx,
		direct: true, roomSize: 2, sourceCount: 3,
		senderBandwidth: bandwidth,
		outputs:         mediaFrames, controls: controls,
		connected: make(chan error, 1), failed: make(chan error, 1),
		ready: make(chan struct{}), stop: cancel,
		directCall: &directCallState{
			peerID: request.PeerID, initiator: request.RemoteOffer == "",
			opened: make(chan struct{}), incoming: make(chan []byte, 16), routeWake: make(chan struct{}, 1),
		},
	}
	api, err := newWebRTCAPIWithPolicy(bandwidth, network, policy, &directMediaGate{epoch: &b.directMediaEpoch})
	if err != nil {
		return nil, err
	}
	pc, err := api.NewPeerConnection(config)
	if err != nil {
		return nil, fmt.Errorf("create direct peer connection: %w", err)
	}
	b.peer = pc
	b.directCall.localICETrickle.Store(true)
	initialICECtx, initialICECancel := context.WithCancel(ctx)
	b.directCall.initialICECancel = initialICECancel
	remoteDescriptionSet := make(chan string, 1)
	b.directCall.initialICEWorkers.Add(1)
	b.startWorker(func() {
		defer b.directCall.initialICEWorkers.Done()
		b.applyDirectCandidates(initialICECtx, pc, iceCandidates, remoteDescriptionSet)
	})
	relayReady := make(chan struct{})
	releaseRelays := sync.OnceFunc(func() { close(relayReady) })
	wakeRoute := func() {
		select {
		case b.directCall.routeWake <- struct{}{}:
		default:
		}
	}
	pc.SCTP().Transport().ICETransport().OnSelectedCandidatePairChange(func(*webrtc.ICECandidatePair) {
		bandwidth.reset()
		wakeRoute()
	})
	fail := func(err error) (*bridge, error) {
		b.shutdown()
		b.workers.Wait()
		return nil, err
	}
	pc.OnICEConnectionStateChange(func(state webrtc.ICEConnectionState) {
		defer wakeRoute()
		switch state {
		case webrtc.ICEConnectionStateConnected, webrtc.ICEConnectionStateCompleted:
			releaseRelays()
			select {
			case b.connected <- nil:
			default:
			}
		case webrtc.ICEConnectionStateFailed:
			select {
			case <-b.ready:
			default:
				b.failDirect(errors.New("direct-call ICE failed"))
			}
			fallthrough
		case webrtc.ICEConnectionStateDisconnected:
			if b.directCall.restartAwaitingICE.Load() {
				b.directCall.restartSawChecking.Store(true)
			}
			bandwidth.reset()
			b.resetScreenPacer()
		case webrtc.ICEConnectionStateChecking:
			if b.directCall.restartAwaitingICE.Load() {
				b.directCall.restartSawChecking.Store(true)
			}
		}
	})
	pc.OnConnectionStateChange(func(state webrtc.PeerConnectionState) {
		if state == webrtc.PeerConnectionStateFailed && pc.ICEConnectionState() != webrtc.ICEConnectionStateFailed {
			b.failDirect(errors.New("direct-call peer connection failed"))
		}
	})
	pc.OnTrack(func(track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver) {
		source := directSourceIndex(track.ID())
		if source < 0 {
			return
		}
		expected, _ := sourceCodec(byte(source))
		if track.Kind() == expected && (source != 2 || isScreenCodec(track.Codec().MimeType)) &&
			(source == 2 || track.Codec().MimeType == directCodec(source)) {
			b.startWorker(func() { b.readRemote(ctx, track, receiver, 1, byte(source)) })
		}
	})

	answering := request.RemoteOffer != ""
	if answering {
		pc.OnDataChannel(b.configureDirectControl)
	} else {
		channel, createErr := pc.CreateDataChannel(directControlLabel, nil)
		if createErr != nil {
			return fail(createErr)
		}
		b.configureDirectControl(channel)
	}
	for source, name := range directMediaSources {
		_, capability := sourceCodec(byte(source))
		var track webrtc.TrackLocal
		if source == 2 {
			track, err = webrtc.NewTrackLocalStaticRTP(capability, "screen-av1", "rokat-call")
		} else {
			track, err = webrtc.NewTrackLocalStaticSample(capability, name, "rokat-call")
		}
		trackErr := err
		if trackErr != nil {
			return fail(trackErr)
		}
		if source == 2 {
			b.screenTrack = track.(*webrtc.TrackLocalStaticRTP)
		} else {
			b.tracks[source] = track.(*webrtc.TrackLocalStaticSample)
		}
		transceiver, addErr := pc.AddTransceiverFromTrack(track,
			webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendrecv})
		if addErr != nil {
			return fail(addErr)
		}
		if source == 2 {
			if addErr = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecAV1)); addErr != nil {
				return fail(fmt.Errorf("set direct AV1 screen codec preference: %w", addErr))
			}
		}
	}
	h264Track, err := webrtc.NewTrackLocalStaticRTP(screenCodecCapability(videoCodecH264), "screen-h264", "rokat-call")
	if err != nil {
		return fail(fmt.Errorf("create H.264 direct screen track: %w", err))
	}
	b.screenH264Track = h264Track
	transceiver, err := pc.AddTransceiverFromTrack(h264Track,
		webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendrecv})
	if err != nil {
		return fail(fmt.Errorf("add H.264 direct screen track: %w", err))
	}
	if err = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecH264)); err != nil {
		return fail(fmt.Errorf("set direct H.264 screen codec preference: %w", err))
	}
	if err = b.initializeScreenRTP(); err != nil {
		return fail(fmt.Errorf("initialize direct screen RTP state: %w", err))
	}

	var local webrtc.SessionDescription
	if answering {
		// The answer must pair the existing local senders with the offered MIDs.
		if err = pc.SetRemoteDescription(webrtc.SessionDescription{
			Type: webrtc.SDPTypeOffer, SDP: request.RemoteOffer,
		}); err != nil {
			return fail(err)
		}
		usernameFragment, fragmentErr := iceUsernameFragment(request.RemoteOffer)
		if fragmentErr != nil {
			return fail(fragmentErr)
		}
		remoteDescriptionSet <- usernameFragment
		local, err = pc.CreateAnswer(nil)
	} else {
		local, err = pc.CreateOffer(nil)
	}
	if err != nil {
		return fail(err)
	}
	localUsernameFragment, err := iceUsernameFragment(local.SDP)
	if err != nil {
		return fail(err)
	}
	// Initial trickle belongs to this ICE generation. Pion starts gathering on SetLocalDescription.
	localICECandidates := make(chan *webrtc.ICECandidate, maxICECandidates)
	b.directCall.initialICEWorkers.Add(1)
	b.startWorker(func() {
		defer b.directCall.initialICEWorkers.Done()
		if err := sendDirectCandidates(initialICECtx, controls, localICECandidates, localUsernameFragment, relayReady, b.policy); err != nil && initialICECtx.Err() == nil {
			b.failDirect(err)
		}
	})
	pc.OnICECandidate(func(candidate *webrtc.ICECandidate) {
		if !b.beginInitialICECallback() {
			return
		}
		defer b.directCall.localICECallbacks.Done()
		select {
		case <-initialICECtx.Done():
		case localICECandidates <- candidate:
		default:
			b.failDirect(errors.New("direct-call local ICE candidate queue is full"))
		}
	})
	if err = pc.SetLocalDescription(local); err != nil {
		return fail(err)
	}
	// LocalDescription() may already include gathered candidates, bypassing trickle order.
	if err = enqueue(ctx, controls, outputFrame{kind: frameLocalDescription, data: []byte(sanitizePublicSDP(local.SDP, b.policy))}); err != nil {
		return fail(err)
	}
	if !answering {
		select {
		case frame := <-inputs:
			if frame.kind != frameDirectDescription {
				return fail(errors.New("expected direct-call answer"))
			}
			if err = pc.SetRemoteDescription(webrtc.SessionDescription{
				Type: webrtc.SDPTypeAnswer, SDP: string(frame.payload),
			}); err != nil {
				return fail(err)
			}
			usernameFragment, fragmentErr := iceUsernameFragment(string(frame.payload))
			if fragmentErr != nil {
				return fail(fragmentErr)
			}
			remoteDescriptionSet <- usernameFragment
		case <-ctx.Done():
			return fail(ctx.Err())
		}
	}
	// Start the window only after installing both descriptions. A restart uses
	// fully gathered SDP, independent of this initial exchange.
	time.AfterFunc(initialDirectWindow, releaseRelays)
	return b, nil
}

func sendDirectCandidates(ctx context.Context, controls chan<- outputFrame, candidates <-chan *webrtc.ICECandidate,
	generation string, relayReady <-chan struct{}, policies ...mediaPolicy) error {
	send := func(candidate *webrtc.ICECandidate) error {
		var init webrtc.ICECandidateInit
		if candidate != nil {
			init = candidate.ToJSON()
			sanitized, ok := sanitizePublicCandidate(init.Candidate, policies...)
			if !ok {
				return nil
			}
			init.Candidate = sanitized
		}
		init.UsernameFragment = &generation
		return enqueue(ctx, controls, outputFrame{kind: frameDirectCandidateOutput, data: mustJSON(init)})
	}

	var relays []*webrtc.ICECandidate
	for {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-relayReady:
			relayReady = nil
			for _, relay := range relays {
				if err := send(relay); err != nil {
					return err
				}
			}
			relays = nil
			if candidates == nil {
				return send(nil)
			}
		case candidate := <-candidates:
			if candidate == nil {
				if len(relays) == 0 {
					return send(nil)
				}
				// The end marker must follow all candidates of this generation.
				candidates = nil
				continue
			}
			if relayReady != nil && candidate.Typ == webrtc.ICECandidateTypeRelay {
				if len(relays) >= maxICECandidates {
					return errors.New("too many pending direct-call relay candidates")
				}
				relays = append(relays, candidate)
				continue
			}
			if err := send(candidate); err != nil {
				return err
			}
		}
	}
}

func (b *bridge) beginInitialICECallback() bool {
	call := b.directCall
	call.iceCallbackMu.Lock()
	defer call.iceCallbackMu.Unlock()
	if !call.localICETrickle.Load() {
		return false
	}
	call.localICECallbacks.Add(1)
	return true
}

func (b *bridge) stopInitialICETrickle() {
	call := b.directCall
	call.iceCallbackMu.Lock()
	call.localICETrickle.Store(false)
	call.iceCallbackMu.Unlock()
	call.localICECallbacks.Wait()
	if call.initialICECancel != nil {
		call.initialICECancel()
	}
	call.initialICEWorkers.Wait()
}

var directMediaSources = [...]string{"microphone", "screen-audio", "screen"}

func (b *bridge) applyDirectCandidates(ctx context.Context, peer *webrtc.PeerConnection,
	candidates <-chan inputFrame, remoteDescriptionSet <-chan string) {
	var remoteUsernameFragment string
	select {
	case <-ctx.Done():
		return
	case remoteUsernameFragment = <-remoteDescriptionSet:
	}
	for {
		select {
		case <-ctx.Done():
			return
		case frame := <-candidates:
			if len(frame.payload) == 0 || len(frame.payload) > 4096 {
				b.failDirect(errors.New("invalid direct-call ICE candidate size"))
				return
			}
			var candidate webrtc.ICECandidateInit
			if err := json.Unmarshal(frame.payload, &candidate); err != nil {
				b.failDirect(fmt.Errorf("invalid direct-call ICE candidate JSON: %w", err))
				return
			}
			if len(candidate.Candidate) > 2048 {
				b.failDirect(errors.New("invalid direct-call ICE candidate length"))
				return
			}
			if candidate.UsernameFragment == nil || *candidate.UsernameFragment != remoteUsernameFragment {
				b.failDirect(errors.New("direct-call ICE candidate generation mismatch"))
				return
			}
			if err := peer.AddICECandidate(candidate); err != nil {
				b.failDirect(fmt.Errorf("apply direct-call ICE candidate: %w", err))
				return
			}
		}
	}
}

func iceUsernameFragment(description string) (string, error) {
	var usernameFragment string
	for line := range strings.SplitSeq(description, "\n") {
		attribute, value, found := strings.Cut(strings.TrimSuffix(line, "\r"), ":")
		if !found || !strings.EqualFold(attribute, "a=ice-ufrag") {
			continue
		}
		if len(value) < 4 || len(value) > 256 || strings.ContainsAny(value, " \t\r\n") {
			return "", errors.New("invalid direct-call ICE username fragment")
		}
		if usernameFragment != "" && usernameFragment != value {
			return "", errors.New("direct-call SDP contains multiple ICE generations")
		}
		usernameFragment = value
	}
	if usernameFragment == "" {
		return "", errors.New("direct-call SDP has no ICE username fragment")
	}
	return usernameFragment, nil
}

func directSourceIndex(source string) int {
	if source == "screen-av1" || source == "screen-h264" {
		return 2
	}
	for i, name := range directMediaSources {
		if source == name {
			return i
		}
	}
	return -1
}

func directCodec(source int) string {
	if source == 2 {
		return webrtc.MimeTypeAV1
	}
	return webrtc.MimeTypeOpus
}

func isScreenCodec(mimeType string) bool {
	return strings.EqualFold(mimeType, webrtc.MimeTypeAV1) || strings.EqualFold(mimeType, webrtc.MimeTypeH264)
}

func normalizedScreenCodec(codec string, source int) string {
	if source != 2 {
		return ""
	}
	if parsed, err := parseScreenCodec(codec); err == nil && parsed == videoCodecH264 {
		return "h264"
	}
	return "av1"
}

func (b *bridge) configureDirectControl(channel *webrtc.DataChannel) {
	call := b.directCall
	if channel.Label() != directControlLabel || !channel.Ordered() ||
		channel.MaxRetransmits() != nil || channel.MaxPacketLifeTime() != nil ||
		!call.channel.CompareAndSwap(nil, channel) {
		_ = channel.Close()
		return
	}
	channel.OnOpen(func() { close(call.opened) })
	channel.OnClose(func() { b.failDirect(errors.New("direct-call control channel closed")) })
	channel.OnMessage(func(message webrtc.DataChannelMessage) {
		if !message.IsString || len(message.Data) > 1024 {
			return
		}
		select {
		case call.incoming <- message.Data:
		default:
			b.failDirect(errors.New("direct-call control queue is full"))
		}
	})
}

func (b *bridge) waitForDirectChannel(ctx context.Context) error {
	select {
	case <-b.directCall.opened:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	case err := <-b.failed:
		return err
	case <-time.After(8 * time.Second):
		return errors.New("direct-call control channel timed out")
	}
}

func (b *bridge) failDirect(err error) {
	select {
	case b.failed <- err:
	default:
	}
}

func (b *bridge) handleLocalDirectControl(ctx context.Context, payload []byte) error {
	var control directControl
	if err := json.Unmarshal(payload, &control); err != nil {
		return err
	}
	source := directSourceIndex(control.Source)
	if source < 0 || (control.Type != "publish" && control.Type != "subscribe") {
		return errors.New("invalid direct-call media control")
	}
	if control.Type == "publish" && source == 2 {
		codec, err := parseScreenCodec(control.Codec)
		if err != nil {
			return err
		}
		b.setScreenCodec(codec)
		b.setScreenPublishing(control.Enabled)
	}
	normalized := mustJSON(control)
	if control.Type == "publish" || source == 2 {
		if err := b.directCall.channel.Load().SendText(string(normalized)); err != nil {
			return err
		}
	}
	return enqueue(ctx, b.controls, outputFrame{kind: frameControl, data: normalized})
}

func (b *bridge) handleRemoteDirectControl(ctx context.Context, payload []byte) error {
	var control directControl
	if err := json.Unmarshal(payload, &control); err != nil {
		return nil
	}
	source := directSourceIndex(control.Source)
	if source < 0 {
		return nil
	}
	switch control.Type {
	case "publish":
		call := b.directCall
		if control.Enabled {
			if source == 2 && (control.Width == nil || control.Height == nil || control.FramesPerSecond == nil ||
				*control.Width < 1 || *control.Width > 7680 || *control.Height < 1 || *control.Height > 4320 ||
				*control.FramesPerSecond < 1 || *control.FramesPerSecond > 60) {
				return nil
			}
			call.epoch++
			call.tracks[source] = &directTrack{
				Slot: 1, Identity: call.peerID, Source: control.Source, Epoch: call.epoch,
				Codec: normalizedScreenCodec(control.Codec, source),
				Width: control.Width, Height: control.Height, FramesPerSecond: control.FramesPerSecond,
				TargetBitrateKbps: control.TargetBitrateKbps,
			}
		} else {
			call.tracks[source] = nil
		}
		tracks := make([]*directTrack, 0, len(call.tracks))
		for _, track := range call.tracks {
			if track != nil {
				tracks = append(tracks, track)
			}
		}
		roster := struct {
			Type   string         `json:"type"`
			Tracks []*directTrack `json:"tracks"`
		}{"roster", tracks}
		return enqueue(ctx, b.controls, outputFrame{kind: frameControl, data: mustJSON(roster)})
	case "subscribe":
		if source != 2 {
			return nil
		}
		b.setScreenDemand(control.Enabled)
		control.Type = "video-demand"
		return enqueue(ctx, b.controls, outputFrame{kind: frameControl, data: mustJSON(control)})
	default:
		return nil
	}
}

func (b *bridge) directRoute() byte {
	state := b.peer.ICEConnectionState()
	if state != webrtc.ICEConnectionStateConnected && state != webrtc.ICEConnectionStateCompleted {
		return 0
	}
	transport := b.peer.SCTP().Transport().ICETransport()
	pair, err := transport.GetSelectedCandidatePair()
	if err != nil || pair == nil || pair.Local == nil || pair.Remote == nil {
		return 0
	}
	if pair.Local.Typ == webrtc.ICECandidateTypeRelay || pair.Remote.Typ == webrtc.ICECandidateTypeRelay {
		return 2
	}
	return 1
}

func (b *bridge) restartDirectICE(ctx context.Context, request directRestartRequest) error {
	call := b.directCall
	b.stopInitialICETrickle()
	if request.Operation == "offer" || request.Operation == "answer" {
		if err := b.updateDirectICEServers(ctx, request.ICEServers); err != nil {
			return err
		}
		if err := b.setDirectRestarting(ctx); err != nil {
			return err
		}
		call.restartSawChecking.Store(false)
		call.restartAwaitingICE.Store(true)
	}
	switch request.Operation {
	case "offer":
		offer, err := b.peer.CreateOffer(&webrtc.OfferOptions{ICERestart: true})
		if err != nil {
			return errors.New("could not create restart offer")
		}
		sdp, err := b.gatherDirectICE(ctx, offer)
		if err != nil {
			return err
		}
		call.restartAwaitingApply.Store(true)
		call.restartBusy.Store(false)
		return enqueue(ctx, b.controls, outputFrame{kind: frameDirectIceRestart, data: []byte(sdp)})
	case "answer":
		if err := b.peer.SetRemoteDescription(webrtc.SessionDescription{
			Type: webrtc.SDPTypeOffer, SDP: request.Description,
		}); err != nil {
			return errors.New("could not apply restart offer")
		}
		answer, err := b.peer.CreateAnswer(nil)
		if err != nil {
			return errors.New("could not create restart answer")
		}
		sdp, err := b.gatherDirectICE(ctx, answer)
		if err != nil {
			return err
		}
		if err = enqueue(ctx, b.controls, outputFrame{kind: frameDirectIceRestart, data: []byte(sdp)}); err != nil {
			return err
		}
		return b.waitForDirectICE(ctx)
	case "apply":
		call.restartAwaitingApply.Store(false)
		if err := b.peer.SetRemoteDescription(webrtc.SessionDescription{
			Type: webrtc.SDPTypeAnswer, SDP: request.Description,
		}); err != nil {
			return errors.New("could not apply restart answer")
		}
		if err := b.waitForDirectICE(ctx); err != nil {
			return err
		}
		return enqueue(ctx, b.controls, outputFrame{kind: frameDirectIceRestart, data: []byte{1}})
	default:
		return errors.New("unsupported direct-call ICE restart operation")
	}
}

func (b *bridge) updateDirectICEServers(ctx context.Context, servers []webrtc.ICEServer) error {
	configuration, err := buildICEConfiguration(roomGreeting{ICEServers: servers}, b.policy)
	if err != nil {
		return errors.New("invalid refreshed ICE configuration")
	}
	// Trickle can connect while the local ICE agent is still reading its STUN/TURN URLs.
	// Wait only before replacing those URLs for restart. Media stays on the established pair.
	deadline, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	select {
	case <-webrtc.GatheringCompletePromise(b.peer):
	case <-deadline.Done():
		return fmt.Errorf("waiting for local ICE gathering before restart: %w", deadline.Err())
	}
	current := b.peer.GetConfiguration()
	current.ICEServers = configuration.ICEServers
	current.ICETransportPolicy = configuration.ICETransportPolicy
	if err := b.peer.SetConfiguration(current); err != nil {
		return errors.New("could not update ICE configuration")
	}
	return nil
}

func (b *bridge) waitForDirectICE(ctx context.Context) error {
	deadline, cancel := context.WithTimeout(ctx, mediaICERestartTimeout)
	defer cancel()
	ticker := time.NewTicker(100 * time.Millisecond)
	defer ticker.Stop()
	for {
		if b.directCall.restartSawChecking.Load() {
			restored, err := b.tryRestoreDirectRoute(deadline)
			if restored || err != nil {
				return err
			}
		}
		select {
		case <-ticker.C:
		case <-deadline.Done():
			return errors.New("ICE restart connection timed out")
		}
	}
}

func (b *bridge) gatherDirectICE(ctx context.Context, description webrtc.SessionDescription) (string, error) {
	gathered := webrtc.GatheringCompletePromise(b.peer)
	if err := b.peer.SetLocalDescription(description); err != nil {
		return "", errors.New("could not set local restart description")
	}
	deadline, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	select {
	case <-gathered:
		if local := b.peer.LocalDescription(); local != nil && local.SDP != "" {
			return sanitizePublicSDP(local.SDP, b.policy), nil
		}
		return "", errors.New("local restart description is unavailable")
	case <-deadline.Done():
		return "", errors.New("ICE restart gathering timed out")
	}
}

func (b *bridge) setDirectRestarting(ctx context.Context) error {
	call := b.directCall
	call.routeMu.Lock()
	defer call.routeMu.Unlock()
	if b.restarting.Swap(true) {
		return nil
	}
	b.senderBandwidth.reset()
	b.resetScreenPacer()
	return b.publishDirectRoute(ctx, 0)
}

func (b *bridge) tryRestoreDirectRoute(ctx context.Context) (bool, error) {
	call := b.directCall
	call.routeMu.Lock()
	defer call.routeMu.Unlock()
	next := b.directRoute()
	if next == 0 {
		return false, nil
	}
	b.resetScreenPacer()
	b.restarting.Store(false)
	call.restartAwaitingICE.Store(false)
	call.restartBusy.Store(false)
	previous := call.route
	if err := b.publishDirectRoute(ctx, next); err != nil {
		return false, err
	}
	return true, b.refreshDirectScreen(ctx, previous != 0)
}

// Request independent frames for both directions after a route or lease recovers.
func (b *bridge) refreshDirectScreen(ctx context.Context, requestLocal bool) error {
	if b.directMediaEpoch.Load()&1 != 0 {
		return nil
	}
	for _, receiver := range b.peer.GetReceivers() {
		track := receiver.Track()
		if track == nil {
			continue
		}
		switch track.ID() {
		case "screen-av1":
			b.requestVideoPLI(ctx, 1, 2, videoCodecAV1, track.SSRC(), "directRouteRestored", 0)
		case "screen-h264":
			b.requestVideoPLI(ctx, 1, 2, videoCodecH264, track.SSRC(), "directRouteRestored", 0)
		}
	}
	if requestLocal {
		return enqueue(ctx, b.controls, managedScreenKeyframe("directRouteRestored"))
	}
	return nil
}

func (b *bridge) updateDirectRoute(ctx context.Context) error {
	call := b.directCall
	call.routeMu.Lock()
	defer call.routeMu.Unlock()
	if b.restarting.Load() {
		return nil
	}
	return b.publishDirectRoute(ctx, b.directRoute())
}

// The caller holds routeMu so scheduled samples cannot overtake restart notifications.
func (b *bridge) publishDirectRoute(ctx context.Context, next byte) error {
	call := b.directCall
	previous := call.route
	if previous == next {
		return nil
	}
	call.route = next
	if (previous == 0) != (next == 0) {
		connected := byte(0)
		if next != 0 {
			connected = 1
		}
		if err := enqueue(ctx, b.controls, outputFrame{kind: frameConnectivity, data: []byte{connected}}); err != nil {
			return err
		}
	}
	return enqueue(ctx, b.controls, outputFrame{kind: frameDirectRoute, data: []byte{next}})
}

func (b *bridge) reportDirectRoute(ctx context.Context) {
	ticker := time.NewTicker(time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-b.directCall.routeWake:
		case <-ticker.C:
		}
		if err := b.updateDirectRoute(ctx); err != nil {
			return
		}
	}
}
