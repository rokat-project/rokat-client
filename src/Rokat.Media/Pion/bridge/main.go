package main

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/gorilla/websocket"
	"github.com/pion/ice/v4"
	"github.com/pion/interceptor"
	"github.com/pion/interceptor/pkg/nack"
	"github.com/pion/rtcp"
	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
	"github.com/pion/transport/v5"
	"github.com/pion/webrtc/v4"
	"github.com/pion/webrtc/v4/pkg/media"
	"github.com/pion/webrtc/v4/pkg/media/samplebuilder"
	"rokat.local/pion-desktop-bridge/internal/transportfeedback"
)

const (
	maxFrameBytes                   = 8 << 20
	maxQueuedFrames                 = 128
	frameConnect               byte = 1
	frameControl               byte = 2
	frameMicrophone            byte = 3
	frameScreenAudio           byte = 4
	frameScreenVideo           byte = 5
	frameCameraVideo           byte = 6
	frameCameraLayer           byte = 7
	frameConnectDirect         byte = 11
	frameDirectDescription     byte = 12
	frameVideoKeyframe         byte = 18
	frameRequestVideoKeyframe  byte = 19
	frameDirectIceRestart      byte = 21
	frameDirectCandidateInput  byte = 22
	frameScreenFrameDequeued   byte = 33
	frameDirectMediaPause      byte = 35
	frameLocalDescription      byte = 108
	frameDirectRoute           byte = 109
	frameDirectCandidateOutput byte = 110
	frameShutdown              byte = 0
	frameMarkingURI                 = "urn:ietf:params:rtp-hdrext:framemarking"
	videoMTU                        = 1100
	mediaReceiveMTU                 = 1500
	videoPLIInterval                = 350 * time.Millisecond
	videoSampleBuilderMaxLate       = 1024
	videoCodecAV1              byte = 1
	videoCodecH264             byte = 2
)

type connectRequest struct {
	LanServerHost string `json:"lanServerHost"`
	URL           string `json:"url"`
	Token         string `json:"token"`
	InstanceID    string `json:"instanceId"`
	IdentityKey   string `json:"identityKey"`
}

type roomGreeting struct {
	Slot               int                `json:"slot"`
	RoomSize           int                `json:"roomSize"`
	SourceCount        int                `json:"sourceCount"`
	ICEServers         []webrtc.ICEServer `json:"iceServers,omitempty"`
	ICETransportPolicy string             `json:"iceTransportPolicy,omitempty"`
}

func (g roomGreeting) validAssignment() bool {
	return g.RoomSize >= 2 && g.RoomSize <= 32 && g.Slot >= 0 && g.Slot < g.RoomSize &&
		(g.SourceCount == 3 || g.SourceCount == 4)
}

type offerRequest struct {
	Slot    int    `json:"slot"`
	Offer   string `json:"offer"`
	Trickle bool   `json:"trickle"`
}

type answerResponse struct {
	Answer string `json:"answer"`
}

type outputFrame struct {
	kind byte
	data []byte
}

type bridge struct {
	policy                  mediaPolicy
	ctx                     context.Context
	peer                    *webrtc.PeerConnection
	socket                  *websocket.Conn
	direct                  bool
	directCall              *directCallState
	directMediaEpoch        atomic.Uint64 // Odd epochs suspend media until the peer lease is renewed.
	slot                    int
	roomSize                int
	tracks                  [4]*webrtc.TrackLocalStaticSample
	cameraTrack             *webrtc.TrackLocalStaticRTP
	screenTrack             *webrtc.TrackLocalStaticRTP
	screenH264Track         *webrtc.TrackLocalStaticRTP
	activeScreenCodec       atomic.Uint32
	screenPacer             *screenPacer
	screenTrace             screenTrace
	sourceCount             int
	outputs                 chan<- outputFrame
	controls                chan<- outputFrame
	writeMu                 sync.Mutex
	signalingWrites         atomic.Int32
	previewWrites           chan inputFrame
	closeOnce               sync.Once
	stop                    context.CancelFunc
	stopSocketWatcher       func() bool
	connected               chan error
	failed                  chan error
	restartNeeded           chan struct{}
	restartRequested        atomic.Bool
	restartReply            chan restartMessage
	turnRenewPending        atomic.Pointer[turnRenewAttempt]
	turnPairChanged         chan struct{}
	restarting              atomic.Bool
	videoLoss               [2]atomic.Pointer[videoLossSample]
	senderBandwidth         *screenBandwidth
	roomBitrateMu           sync.Mutex
	roomScreenPublished     bool
	roomTargetBitrate       *roomBitrateSample
	roomBitrateSent         uint32
	roomBitrateCuts         chan struct{}
	signalingDone           chan struct{}
	ready                   chan struct{}
	droppedMedia            atomic.Uint64
	cameraSeq               uint16
	cameraTimestamp         uint32
	cameraMarkingID         uint8
	cameraUnit              cameraTemporalUnit
	cameraNeedsKeyframe     atomic.Bool
	cameraRestartGeneration atomic.Uint64
	workerMu                sync.Mutex
	closing                 bool
	workers                 sync.WaitGroup
	videoPLIMu              sync.Mutex
	videoPLIAt              [32][3]time.Time
}

func main() {}

func runSession(inputs <-chan inputFrame, audioInputs <-chan inputFrame, iceCandidates <-chan inputFrame, events chan<- outputFrame,
	stop <-chan struct{}) {
	ctx, cancel := context.WithCancel(context.Background())
	watchDone := make(chan struct{})
	go func() {
		defer close(watchDone)
		select {
		case <-stop:
			cancel()
		case <-ctx.Done():
		}
	}()
	defer func() {
		cancel()
		<-watchDone
	}()
	mediaOutput := make(chan outputFrame, maxQueuedFrames)
	controlOutput := make(chan outputFrame, 64)
	outputDone := make(chan struct{})
	go dispatchOutputs(controlOutput, mediaOutput, events, ctx.Done(), outputDone)
	defer func() {
		cancel()
		close(controlOutput)
		close(mediaOutput)
		<-outputDone
	}()

	var first inputFrame
	var open bool
	select {
	case first, open = <-inputs:
	case <-stop:
		return
	}
	if !open {
		log.Printf("read connect frame: input session closed")
		return
	}
	if first.kind != frameConnect && first.kind != frameConnectDirect {
		log.Print("first Pion client frame must be connect")
		return
	}

	var b *bridge
	var err error
	direct := first.kind == frameConnectDirect
	if direct {
		var request directConnectRequest
		if err = json.Unmarshal(first.payload, &request); err == nil {
			b, err = connectDirect(ctx, cancel, request, inputs, iceCandidates, controlOutput, mediaOutput)
		}
	} else {
		var request connectRequest
		err = json.Unmarshal(first.payload, &request)
		if err == nil {
			b, err = connect(ctx, cancel, request, controlOutput, mediaOutput)
		}
	}
	if err != nil {
		log.Printf("connect media bridge: %v", err)
		return
	}
	defer func() {
		b.shutdown()
		b.workers.Wait()
	}()

	if err = b.waitForICE(ctx); err != nil {
		log.Printf("ICE connection: %v", err)
		return
	}
	var directRoute byte
	if direct {
		if err = b.waitForDirectChannel(ctx); err != nil {
			log.Printf("direct-call control: %v", err)
			return
		}
		directRoute = b.directRoute()
		b.directCall.route = directRoute
		if err = enqueue(ctx, b.controls, outputFrame{kind: frameDirectRoute, data: []byte{directRoute}}); err != nil {
			return
		}
		if err = enqueue(ctx, b.controls, outputFrame{kind: frameConnectDirect, data: []byte{1}}); err != nil {
			return
		}
	} else if err = enqueue(ctx, b.controls, outputFrame{kind: frameConnect, data: mustJSON(roomGreeting{
		Slot: b.slot, RoomSize: b.roomSize, SourceCount: b.sourceCount,
	})}); err != nil {
		log.Printf("write ready event: %v", err)
		return
	}
	close(b.ready)
	b.startWorker(func() {
		err := dispatchAudio(ctx, audioInputs, func(frame inputFrame) error {
			return b.handleInput(ctx, frame.kind, frame.payload)
		})
		if err != nil {
			select {
			case b.failed <- err:
			case <-ctx.Done():
			default:
			}
		}
	})
	b.startWorker(func() { b.writeStatistics(ctx) })
	b.startScreenPacer(ctx)
	if !direct {
		b.startWorker(func() { b.readNotifications(ctx) })
		b.startWorker(func() { b.maintainICE(ctx) })
	}
	b.readPLI(ctx)
	var directInput <-chan []byte
	if direct {
		directInput = b.directCall.incoming
		b.startWorker(func() { b.reportDirectRoute(ctx) })
	}

	for {
		select {
		case frame, open := <-inputs:
			if !open {
				return
			}
			if frame.kind == frameShutdown {
				return
			}
			if err = b.handleInput(ctx, frame.kind, frame.payload); err != nil {
				log.Printf("handle Pion client frame kind=%d: %v", frame.kind, err)
				return
			}
		case message := <-directInput:
			if err = b.handleRemoteDirectControl(ctx, message); err != nil {
				return
			}
		case <-b.signalingDone:
			return
		case <-ctx.Done():
			return
		case err = <-b.failed:
			log.Printf("media transport stopped: %v", err)
			return
		}
	}
}

type inputFrame struct {
	kind     byte
	payload  []byte
	queuedAt time.Time
}

// Audio has its own worker so signaling and camera writes cannot stall it.
func dispatchAudio(ctx context.Context, inputs <-chan inputFrame, write func(inputFrame) error) error {
	for {
		select {
		case <-ctx.Done():
			return nil
		case frame, open := <-inputs:
			if !open || ctx.Err() != nil {
				return nil
			}
			// A stalled transport must not replay stale microphone or screen audio.
			if time.Since(frame.queuedAt) > 100*time.Millisecond {
				continue
			}
			if err := write(frame); err != nil {
				return err
			}
		}
	}
}

func connect(ctx context.Context, cancel context.CancelFunc, request connectRequest, controls chan<- outputFrame, mediaFrames chan<- outputFrame) (*bridge, error) {
	policy, err := newMediaPolicy(request.LanServerHost, false)
	if err != nil {
		return nil, err
	}
	endpoint, err := signalingURL(request.URL)
	if err != nil {
		return nil, err
	}
	header := http.Header{}
	if request.Token != "" {
		header.Set("Authorization", "Bearer "+request.Token)
	}
	dialer, err := newRokatSignalingDialer(endpoint, request.InstanceID, request.IdentityKey, policy)
	if err != nil {
		return nil, err
	}
	socket, response, err := dialer.DialContext(ctx, endpoint, header)
	if err != nil {
		if response != nil {
			return nil, fmt.Errorf("signaling websocket status %s", response.Status)
		}
		return nil, fmt.Errorf("signaling websocket dial: %w", err)
	}
	socket.SetReadLimit(maxFrameBytes)
	stopSocketWatcher := context.AfterFunc(ctx, func() { _ = socket.Close() })
	keepSocketWatcher := false
	defer func() {
		if !keepSocketWatcher {
			stopSocketWatcher()
		}
	}()

	if err = socket.SetReadDeadline(time.Now().Add(20 * time.Second)); err != nil {
		_ = socket.Close()
		return nil, err
	}
	messageType, data, err := socket.ReadMessage()
	_ = socket.SetReadDeadline(time.Time{})
	if err != nil {
		_ = socket.Close()
		return nil, fmt.Errorf("read room assignment: %w", err)
	}
	if messageType != websocket.TextMessage {
		_ = socket.Close()
		return nil, errors.New("room assignment must be a JSON text message")
	}
	var greeting roomGreeting
	if err = json.Unmarshal(data, &greeting); err != nil {
		_ = socket.Close()
		return nil, fmt.Errorf("decode room assignment: %w", err)
	}
	if !greeting.validAssignment() {
		_ = socket.Close()
		return nil, errors.New("gateway returned an invalid room assignment")
	}
	configuration, err := buildICEConfiguration(greeting, policy)
	if err != nil {
		_ = socket.Close()
		return nil, err
	}

	bandwidth := &screenBandwidth{}
	api, err := newWebRTCAPIWithPolicy(bandwidth, nil, policy)
	if err != nil {
		_ = socket.Close()
		return nil, err
	}
	pc, err := api.NewPeerConnection(configuration)
	if err != nil {
		_ = socket.Close()
		return nil, fmt.Errorf("create peer connection: %w", err)
	}
	b := &bridge{
		policy:            policy,
		ctx:               ctx,
		peer:              pc,
		socket:            socket,
		slot:              greeting.Slot,
		roomSize:          greeting.RoomSize,
		sourceCount:       greeting.SourceCount,
		senderBandwidth:   bandwidth,
		roomBitrateCuts:   make(chan struct{}, 1),
		outputs:           mediaFrames,
		controls:          controls,
		connected:         make(chan error, 1),
		failed:            make(chan error, 1),
		restartNeeded:     make(chan struct{}, 1),
		restartReply:      make(chan restartMessage, 1),
		turnPairChanged:   make(chan struct{}, 1),
		signalingDone:     make(chan struct{}),
		ready:             make(chan struct{}),
		stop:              cancel,
		stopSocketWatcher: stopSocketWatcher,
	}
	pc.SCTP().Transport().ICETransport().OnSelectedCandidatePairChange(func(*webrtc.ICECandidatePair) {
		bandwidth.reset()
		b.notifyTURNPairChanged()
	})
	keepSocketWatcher = true
	fail := func(err error) (*bridge, error) {
		b.shutdown()
		b.workers.Wait()
		return nil, err
	}
	pc.OnICEConnectionStateChange(func(state webrtc.ICEConnectionState) {
		switch state {
		case webrtc.ICEConnectionStateConnected, webrtc.ICEConnectionStateCompleted:
			b.notifyTURNPairChanged()
			select {
			case b.connected <- nil:
			default:
			}
		case webrtc.ICEConnectionStateDisconnected:
			if bandwidth != nil {
				bandwidth.reset()
			}
			b.clearRoomTargetBitrate()
			b.resetScreenPacer()
			b.queueICERestart(false)
		case webrtc.ICEConnectionStateFailed:
			if bandwidth != nil {
				bandwidth.reset()
			}
			b.clearRoomTargetBitrate()
			b.resetScreenPacer()
			select {
			case <-b.ready:
				b.queueICERestart(false)
			default:
				select {
				case b.failed <- errors.New("initial ICE connection failed"):
				default:
				}
			}
		case webrtc.ICEConnectionStateClosed:
			select {
			case b.failed <- fmt.Errorf("ICE entered %s", state.String()):
			default:
			}
		}
	})
	pc.OnTrack(func(track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver) {
		publisher, kind, err := parseRemoteTrack(track, greeting.Slot, greeting.RoomSize)
		if err != nil {
			log.Printf("ignore remote track: %v", err)
			return
		}
		b.startWorker(func() { b.readRemote(ctx, track, receiver, publisher, kind) })
	})

	for kind := byte(0); kind < byte(greeting.SourceCount); kind++ {
		_, capability := sourceCodec(kind)
		var track webrtc.TrackLocal
		if kind == 2 || kind == 3 {
			videoTrack, createErr := webrtc.NewTrackLocalStaticRTP(capability, sourceName(kind), fmt.Sprintf("publisher-%d", greeting.Slot))
			if createErr != nil {
				return fail(fmt.Errorf("create publisher video track: %w", createErr))
			}
			if kind == 2 {
				b.screenTrack = videoTrack
			} else {
				b.cameraTrack = videoTrack
			}
			track = videoTrack
		} else {
			sampleTrack, createErr := webrtc.NewTrackLocalStaticSample(capability, sourceName(kind), fmt.Sprintf("publisher-%d", greeting.Slot))
			if createErr != nil {
				return fail(fmt.Errorf("create publisher sample track: %w", createErr))
			}
			b.tracks[kind] = sampleTrack
			track = sampleTrack
		}
		transceiver, trackErr := pc.AddTransceiverFromTrack(track, webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendonly})
		if trackErr != nil {
			return fail(fmt.Errorf("add publisher transceiver: %w", trackErr))
		}
		if kind == 2 || kind == 3 {
			if trackErr = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecAV1)); trackErr != nil {
				return fail(fmt.Errorf("set AV1 publisher codec preference: %w", trackErr))
			}
		}
	}
	h264Track, trackErr := webrtc.NewTrackLocalStaticRTP(screenCodecCapability(videoCodecH264), "screen-h264-pub", fmt.Sprintf("publisher-%d", greeting.Slot))
	if trackErr != nil {
		return fail(fmt.Errorf("create H.264 screen publisher track: %w", trackErr))
	}
	b.screenH264Track = h264Track
	if err = b.initializeScreenRTP(); err != nil {
		return fail(fmt.Errorf("initialize screen RTP state: %w", err))
	}
	if err = b.initializeCameraRTP(); err != nil {
		return fail(fmt.Errorf("initialize video RTP state: %w", err))
	}
	for slot := 0; slot < greeting.RoomSize; slot++ {
		if slot == greeting.Slot {
			continue
		}
		for kind := byte(0); kind < byte(greeting.SourceCount); kind++ {
			codecKind, _ := sourceCodec(kind)
			transceiver, addErr := pc.AddTransceiverFromKind(codecKind,
				webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionRecvonly})
			if addErr != nil {
				return fail(fmt.Errorf("add receiver transceiver: %w", addErr))
			}
			if codecKind == webrtc.RTPCodecTypeVideo {
				if addErr = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecAV1)); addErr != nil {
					return fail(fmt.Errorf("set AV1 receiver codec preference: %w", addErr))
				}
			}
		}
	}
	transceiver, addErr := pc.AddTransceiverFromTrack(b.screenH264Track,
		webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendonly})
	if addErr != nil {
		return fail(fmt.Errorf("add H.264 screen publisher transceiver: %w", addErr))
	}
	if addErr = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecH264)); addErr != nil {
		return fail(fmt.Errorf("set H.264 screen publisher codec preference: %w", addErr))
	}
	for slot := 0; slot < greeting.RoomSize; slot++ {
		if slot == greeting.Slot {
			continue
		}
		transceiver, addErr := pc.AddTransceiverFromKind(webrtc.RTPCodecTypeVideo,
			webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionRecvonly})
		if addErr != nil {
			return fail(fmt.Errorf("add H.264 screen receiver transceiver for slot %d: %w", slot, addErr))
		}
		if addErr = transceiver.SetCodecPreferences(screenCodecParameters(videoCodecH264)); addErr != nil {
			return fail(fmt.Errorf("set H.264 screen receiver codec preference: %w", addErr))
		}
	}

	if err = b.exchangeInitialICE(ctx); err != nil {
		return fail(err)
	}
	for _, sender := range pc.GetSenders() {
		if sender.Track() == nil || sender.Track().ID() != "camera" {
			continue
		}
		for _, extension := range sender.GetParameters().HeaderExtensions {
			if extension.URI == frameMarkingURI && extension.ID > 0 && extension.ID <= 255 {
				b.cameraMarkingID = uint8(extension.ID)
				break
			}
		}
		break
	}
	log.Printf("signaling completed slot=%d roomSize=%d", greeting.Slot, greeting.RoomSize)
	return b, nil
}

func buildICEConfiguration(greeting roomGreeting, policies ...mediaPolicy) (webrtc.Configuration, error) {
	policyScope := selectedPolicy(policies)
	if len(greeting.ICEServers) > 8 {
		return webrtc.Configuration{}, errors.New("gateway returned too many ICE servers")
	}
	policy := webrtc.ICETransportPolicyAll
	switch greeting.ICETransportPolicy {
	case "", "all":
	case "relay":
		policy = webrtc.ICETransportPolicyRelay
	default:
		return webrtc.Configuration{}, errors.New("gateway returned an unsupported ICE transport policy")
	}

	hasTURN := false
	for index := range greeting.ICEServers {
		server := &greeting.ICEServers[index]
		if len(server.URLs) == 0 || len(server.URLs) > 8 {
			return webrtc.Configuration{}, errors.New("gateway returned an ICE server without valid URLs")
		}
		serverHasTURN := false
		for _, rawURL := range server.URLs {
			if len(rawURL) > 2048 {
				return webrtc.Configuration{}, errors.New("gateway returned an oversized ICE server URL")
			}
			parsed, err := url.Parse(rawURL)
			if err != nil || parsed.User != nil || parsed.Fragment != "" ||
				parsed.Scheme != "stun" && parsed.Scheme != "stuns" && parsed.Scheme != "turn" && parsed.Scheme != "turns" {
				return webrtc.Configuration{}, errors.New("gateway returned an invalid ICE server URL")
			}
			address := parsed.Host
			if address == "" {
				address = parsed.Opaque
			}
			if address == "" || strings.ContainsAny(address, " \t\r\n") {
				return webrtc.Configuration{}, errors.New("gateway returned an invalid ICE server URL")
			}
			host, port, splitErr := net.SplitHostPort(address)
			portNumber, portErr := strconv.Atoi(port)
			if splitErr != nil || portErr != nil || portNumber < 1 || portNumber > 65535 || !policyScope.allowsHost(host) {
				return webrtc.Configuration{}, errors.New("gateway returned a non-public ICE endpoint")
			}
			if parsed.Scheme == "turn" || parsed.Scheme == "turns" {
				serverHasTURN = true
				hasTURN = true
			}
		}
		if serverHasTURN {
			if len(server.Username) == 0 || len(server.Username) > 256 {
				return webrtc.Configuration{}, errors.New("gateway returned incomplete TURN credentials")
			}
			password, ok := server.Credential.(string)
			if !ok || len(password) == 0 || len(password) > 512 {
				return webrtc.Configuration{}, errors.New("gateway returned incomplete TURN credentials")
			}
			server.CredentialType = webrtc.ICECredentialTypePassword
		}
	}
	if policy == webrtc.ICETransportPolicyRelay && !hasTURN {
		return webrtc.Configuration{}, errors.New("relay-only ICE policy requires a TURN server")
	}
	return webrtc.Configuration{ICEServers: greeting.ICEServers, ICETransportPolicy: policy}, nil
}

func newWebRTCAPIWithPolicy(bandwidth *screenBandwidth, network transport.Net, policy mediaPolicy, inner ...interceptor.Factory) (*webrtc.API, error) {
	engine := &webrtc.MediaEngine{}
	for _, codec := range []struct {
		parameters webrtc.RTPCodecParameters
		kind       webrtc.RTPCodecType
	}{
		{parameters: webrtc.RTPCodecParameters{
			RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeOpus, ClockRate: 48000, Channels: 2, SDPFmtpLine: "minptime=10;useinbandfec=1"},
			PayloadType:        111,
		}, kind: webrtc.RTPCodecTypeAudio},
		{parameters: webrtc.RTPCodecParameters{
			RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeAV1, ClockRate: 90000, SDPFmtpLine: "profile=0", RTCPFeedback: []webrtc.RTCPFeedback{{Type: "nack"}, {Type: "nack", Parameter: "pli"}, {Type: "goog-remb"}}},
			PayloadType:        45,
		}, kind: webrtc.RTPCodecTypeVideo},
	} {
		if err := engine.RegisterCodec(codec.parameters, codec.kind); err != nil {
			return nil, fmt.Errorf("register codec: %w", err)
		}
	}
	if err := engine.RegisterCodec(screenCodecParameters(videoCodecH264)[0], webrtc.RTPCodecTypeVideo); err != nil {
		return nil, fmt.Errorf("register H.264 codec: %w", err)
	}
	if err := engine.RegisterHeaderExtension(webrtc.RTPHeaderExtensionCapability{URI: frameMarkingURI}, webrtc.RTPCodecTypeVideo); err != nil {
		return nil, fmt.Errorf("register video frame marking extension: %w", err)
	}
	registry := &interceptor.Registry{}
	for _, factory := range inner {
		registry.Add(factory)
	}
	if err := transportfeedback.RegisterRTX(engine, registry, 45, 46); err != nil {
		return nil, err
	}
	if err := engine.RegisterCodec(screenCodecParameters(videoCodecH264)[1], webrtc.RTPCodecTypeVideo); err != nil {
		return nil, fmt.Errorf("register H.264 RTX codec: %w", err)
	}
	// Register the transport feedback writer inside NACK so retransmissions get a fresh transport sequence and a budget.
	if bandwidth != nil {
		if err := bandwidth.register(engine, registry); err != nil {
			return nil, fmt.Errorf("register sender congestion control: %w", err)
		}
	}
	if err := webrtc.RegisterDefaultInterceptorsWithOptions(engine, registry, webrtc.WithNackGeneratorOptions(
		nack.GeneratorSize(1024), nack.GeneratorInterval(25*time.Millisecond), nack.GeneratorMaxNacksPerPacket(4),
	)); err != nil {
		return nil, fmt.Errorf("register interceptors: %w", err)
	}
	settings, err := mediaTransportSettings(bandwidth != nil && bandwidth.direct, policy)
	if err != nil {
		return nil, err
	}
	if network != nil {
		settings.SetNet(network)
	}
	return webrtc.NewAPI(webrtc.WithMediaEngine(engine), webrtc.WithInterceptorRegistry(registry),
		webrtc.WithSettingEngine(settings)), nil
}

func mediaTransportSettings(directCall bool, policies ...mediaPolicy) (webrtc.SettingEngine, error) {
	policy := selectedPolicy(policies)
	settings := webrtc.SettingEngine{}
	network, err := newPublicICENet(policy)
	if err != nil {
		return settings, err
	}
	settings.SetNet(network)
	settings.SetReceiveMTU(mediaReceiveMTU)
	settings.SetRemoteIPFilter(policy.allowsPeer)
	if policy.lan() && len(policy.networks) > 0 {
		settings.SetIPFilter(policy.allowsLocal)
	}
	settings.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	if directCall {
		settings.SetICETimeouts(2500*time.Millisecond, 25*time.Second, 500*time.Millisecond)
		// Leave room for peer-reflexive checks (1 s), but avoid a second full
		// startup wait after loss detection. Initial trickle has its own head start.
		settings.SetRelayAcceptanceMinWait(1200 * time.Millisecond)
	}
	if err := enableICERenomination(&settings); err != nil {
		return settings, err
	}
	// Pion ICE v4.4.10 checks unselected pairs every 200 ms. Its default budget
	// can exhaust every pair while a media restart is still waiting for the link.
	settings.SetICEMaxBindingRequests(uint16(mediaICERestartTimeout / (200 * time.Millisecond)))
	// A requested retransmission can arrive hundreds of packets after the original
	// during a keyframe burst. Match the receive window to the NACK history.
	settings.SetSRTPReplayProtectionWindow(1024)
	return settings, nil
}

func enableICERenomination(settings *webrtc.SettingEngine) error {
	if err := settings.SetICERenomination(); err != nil {
		return fmt.Errorf("enable automatic ICE renomination: %w", err)
	}
	return nil
}

func sourceCodec(kind byte) (webrtc.RTPCodecType, webrtc.RTPCodecCapability) {
	if kind == 2 || kind == 3 {
		return webrtc.RTPCodecTypeVideo, webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeAV1, ClockRate: 90000, SDPFmtpLine: "profile=0", RTCPFeedback: []webrtc.RTCPFeedback{{Type: "nack"}, {Type: "nack", Parameter: "pli"}, {Type: "goog-remb"}}}
	}
	return webrtc.RTPCodecTypeAudio, webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeOpus, ClockRate: 48000, Channels: 2, SDPFmtpLine: "minptime=10;useinbandfec=1"}
}

func screenCodecCapability(codec byte) webrtc.RTPCodecCapability {
	if codec == videoCodecH264 {
		return webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeH264, ClockRate: 90000,
			SDPFmtpLine:  "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e034",
			RTCPFeedback: []webrtc.RTCPFeedback{{Type: "nack"}, {Type: "nack", Parameter: "pli"}, {Type: "goog-remb"}}}
	}
	_, capability := sourceCodec(2)
	return capability
}

func screenCodecParameters(codec byte) []webrtc.RTPCodecParameters {
	if codec == videoCodecH264 {
		return []webrtc.RTPCodecParameters{
			{RTPCodecCapability: screenCodecCapability(videoCodecH264), PayloadType: 116},
			{RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeRTX, ClockRate: 90000, SDPFmtpLine: "apt=116"}, PayloadType: 117},
		}
	}
	return []webrtc.RTPCodecParameters{
		{RTPCodecCapability: screenCodecCapability(videoCodecAV1), PayloadType: 45},
		{RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeRTX, ClockRate: 90000, SDPFmtpLine: "apt=45"}, PayloadType: 46},
	}
}

func parseScreenCodec(codec string) (byte, error) {
	switch strings.ToLower(codec) {
	case "", "av1":
		return videoCodecAV1, nil
	case "h264", "avc":
		return videoCodecH264, nil
	default:
		return 0, fmt.Errorf("unsupported screen codec %q", codec)
	}
}

func sourceName(kind byte) string {
	switch kind {
	case 0:
		return "opus"
	case 1:
		return "screen-audio"
	case 2:
		return "screen-av1"
	case 3:
		return "camera"
	default:
		return "unknown"
	}
}

func parseRemoteTrack(track *webrtc.TrackRemote, ownSlot, roomSize int) (int, byte, error) {
	name := track.ID()
	kind := byte(255)
	var slotText string
	switch {
	case strings.HasPrefix(name, "screen-audio-"):
		kind, slotText = 1, strings.TrimPrefix(name, "screen-audio-")
	case strings.HasPrefix(name, "camera-"):
		kind, slotText = 3, strings.TrimPrefix(name, "camera-")
	case strings.HasPrefix(name, "screen-av1-"):
		kind, slotText = 2, strings.TrimPrefix(name, "screen-av1-")
	case strings.HasPrefix(name, "screen-h264-"):
		kind, slotText = 2, strings.TrimPrefix(name, "screen-h264-")
	case strings.HasPrefix(name, "opus-"):
		kind, slotText = 0, strings.TrimPrefix(name, "opus-")
	default:
		return 0, 0, fmt.Errorf("unknown remote track id %q", name)
	}
	slot, err := strconv.Atoi(slotText)
	if err != nil || slot < 0 || slot >= roomSize || slot == ownSlot {
		return 0, 0, fmt.Errorf("remote track %q has invalid publisher slot", name)
	}
	expectedMedia, _ := sourceCodec(kind)
	if track.Kind() != expectedMedia {
		return 0, 0, fmt.Errorf("remote track %q has an unexpected media kind", name)
	}
	if kind == 2 && !isScreenCodec(track.Codec().MimeType) {
		return 0, 0, fmt.Errorf("remote screen track %q has an unsupported codec", name)
	}
	return slot, kind, nil
}

func (b *bridge) readRemote(ctx context.Context, track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver, slot int, source byte) {
	select {
	case <-b.ready:
	case <-ctx.Done():
		return
	}
	if source == 2 {
		b.readScreen(ctx, track, slot)
		return
	}
	if source == 3 {
		b.readCamera(ctx, track, receiver, slot)
		return
	}
	// Audio copies the payload before the next read, so it can reuse the RTP storage.
	var buffer [mediaReceiveMTU]byte
	var packet rtp.Packet
	for {
		count, _, err := track.Read(buffer[:])
		if err == nil {
			err = packet.Unmarshal(buffer[:count])
		}
		if err != nil {
			if ctx.Err() == nil {
				log.Printf("remote RTP ended publisher=%d source=%s: %v", slot, sourceName(source), err)
			}
			return
		}
		if b.directMediaEpoch.Load()&1 != 0 || len(packet.Payload) == 0 {
			continue
		}
		data := make([]byte, len(packet.Payload)+3)
		data[0] = byte(slot)
		binary.BigEndian.PutUint16(data[1:3], packet.SequenceNumber)
		copy(data[3:], packet.Payload)
		b.enqueueMedia(ctx, outputFrame{kind: sourceFrameKind(source), data: data})
	}
}

func (b *bridge) readCamera(ctx context.Context, track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver, slot int) {
	const source = 3
	frameMarkingID := uint8(0)
	if receiver != nil {
		for _, extension := range receiver.GetParameters().HeaderExtensions {
			if extension.URI == frameMarkingURI && extension.ID > 0 && extension.ID <= 255 {
				frameMarkingID = uint8(extension.ID)
				break
			}
		}
	}
	markings := make(cameraFrameMarkings, cameraMarkingWindow)
	recovery := cameraSampleRecovery{awaitKeyframe: true}
	builder := newCameraSampleBuilder()
	for {
		packet, _, err := track.ReadRTP()
		if err != nil {
			if ctx.Err() == nil {
				log.Printf("remote RTP ended publisher=%d source=camera: %v", slot, err)
			}
			return
		}
		markings.record(packet, frameMarkingID)
		builder.Push(packet)
		for sample := builder.Pop(); sample != nil; sample = builder.Pop() {
			keyframe, _ := sample.Metadata.(bool)
			marked := markings.consume(sample.PacketTimestamp)
			keyframe = keyframe || marked
			if len(sample.Data) == 0 {
				recovery.shouldForward(false, false, sample.PrevDroppedPackets)
				b.requestVideoPLI(ctx, slot, source, 0, track.SSRC(), "invalidPayload", sample.PacketTimestamp)
				continue
			}
			forward, requestKeyframe := recovery.shouldForward(true, keyframe, sample.PrevDroppedPackets)
			if !forward {
				if requestKeyframe {
					b.requestVideoPLI(ctx, slot, source, 0, track.SSRC(), "waitingForKeyframe", sample.PacketTimestamp)
				}
				continue
			}
			if !b.enqueueMedia(ctx, packAV1Sample(slot, source, keyframe, sample.Data)) {
				recovery.markDropped()
				b.requestVideoPLI(ctx, slot, source, 0, track.SSRC(), "bridgeQueueRejected", sample.PacketTimestamp)
			}
		}
	}
}

func newCameraSampleBuilder() *samplebuilder.SampleBuilder {
	return samplebuilder.New(videoSampleBuilderMaxLate, &codecs.AV1Depacketizer{}, 90000,
		samplebuilder.WithMaxTimeDelay(500*time.Millisecond), samplebuilder.WithPacketHeadHandler(func(head any) any {
			return head.(*codecs.AV1Depacketizer).N
		}))
}

// packAV1Sample writes the same slot and keyframe header for screen and camera samples.
func packAV1Sample(slot int, source byte, keyframe bool, sample []byte) outputFrame {
	return packVideoSample(slot, source, videoCodecAV1, keyframe, sample)
}

func packVideoSample(slot int, source byte, codec byte, keyframe bool, sample []byte) outputFrame {
	prefix := 2
	if source == 2 {
		prefix = 3
	}
	data := make([]byte, len(sample)+prefix)
	data[0] = byte(slot)
	if keyframe {
		data[1] = 1
	}
	if source == 2 {
		data[2] = codec
	}
	copy(data[prefix:], sample)
	return outputFrame{kind: sourceFrameKind(source), data: data}
}

func sourceFrameKind(source byte) byte {
	if source == 1 {
		return frameScreenAudio
	}
	if source == 2 {
		return frameScreenVideo
	}
	if source == 3 {
		return frameCameraVideo
	}
	return frameMicrophone
}

func (b *bridge) handleInput(ctx context.Context, kind byte, payload []byte) error {
	switch kind {
	case frameDirectMediaPause:
		if !b.direct || len(payload) != 1 || payload[0] > 1 {
			return errors.New("invalid direct media pause")
		}
		if b.directMediaEpoch.Load()&1 == uint64(payload[0]) {
			return nil
		}
		b.directMediaEpoch.Add(1)
		b.resetScreenPacer()
		if payload[0] == 0 {
			return b.refreshDirectScreen(ctx, true)
		}
		return nil
	case 34: // managed budget and optional 400 ms transport probe
		if len(payload) != 17 || payload[16] > 1 {
			return errors.New("invalid transport budget")
		}
		if b.senderBandwidth != nil {
			b.senderBandwidth.configure(binary.BigEndian.Uint32(payload), int(binary.BigEndian.Uint32(payload[4:])), int(binary.BigEndian.Uint32(payload[8:])), int(binary.BigEndian.Uint32(payload[12:])), payload[16] != 0)
		}
		return nil
	case frameConnectivity:
		if len(payload) != 1 || payload[0] != 0 {
			return errors.New("invalid ICE restart request")
		}
		b.queueICERestart(true)
		return nil
	case frameDirectIceRestart:
		if !b.direct || len(payload) == 0 || len(payload) > 1<<20 {
			return errors.New("invalid direct-call ICE restart request")
		}
		var request directRestartRequest
		if json.Unmarshal(payload, &request) != nil {
			return errors.New("invalid direct-call ICE restart request")
		}
		call := b.directCall
		switch request.Operation {
		case "offer":
			if !call.initiator || request.Description != "" || len(request.ICEServers) == 0 ||
				call.restartAwaitingApply.Load() || call.restartAwaitingICE.Load() {
				return errors.New("invalid direct-call ICE restart request")
			}
		case "answer":
			if call.initiator || request.Description == "" || len(request.Description) > 1<<20 ||
				len(request.ICEServers) == 0 || call.restartAwaitingICE.Load() {
				return errors.New("invalid direct-call ICE restart request")
			}
		case "apply":
			if !call.initiator || request.Description == "" || len(request.Description) > 1<<20 ||
				len(request.ICEServers) != 0 || !call.restartAwaitingApply.Load() {
				return errors.New("invalid direct-call ICE restart request")
			}
		default:
			return errors.New("invalid direct-call ICE restart request")
		}
		if !call.restartBusy.CompareAndSwap(false, true) {
			return errors.New("direct-call ICE restart is already in progress")
		}
		if !b.startWorker(func() {
			if err := b.restartDirectICE(ctx, request); err != nil {
				select {
				case b.failed <- errors.New("direct-call ICE restart failed"):
				case <-ctx.Done():
				default:
				}
			}
		}) {
			call.restartBusy.Store(false)
			return errors.New("direct-call ICE restart could not start")
		}
		return nil
	case frameRequestVideoKeyframe:
		if len(payload) < 2 || len(payload) > 3 {
			return errors.New("invalid video keyframe request")
		}
		source := payload[1]
		if source != 2 && source != 3 {
			return errors.New("invalid video keyframe request source")
		}
		codec := videoCodecAV1
		if source == 2 {
			if len(payload) != 3 || (payload[2] != videoCodecAV1 && payload[2] != videoCodecH264) {
				return errors.New("invalid screen keyframe request codec")
			}
			codec = payload[2]
		} else if len(payload) != 2 {
			return errors.New("camera keyframe request must not include a screen codec")
		}
		if b.direct {
			if source != 2 || payload[0] != 1 {
				return errors.New("invalid direct-call video keyframe request")
			}
		} else if int(payload[0]) >= b.roomSize || int(payload[0]) == b.slot {
			return errors.New("invalid room video keyframe request slot")
		}
		trackName := sourceName(source)
		if source == 2 && codec == videoCodecH264 {
			trackName = "screen-h264"
		}
		if !b.direct {
			trackName = fmt.Sprintf("%s-%d", trackName, payload[0])
		}
		for _, receiver := range b.peer.GetReceivers() {
			track := receiver.Track()
			if track != nil && track.Kind() == webrtc.RTPCodecTypeVideo && track.ID() == trackName {
				b.requestVideoPLI(ctx, int(payload[0]), source, codec, track.SSRC(), "decodeRecovery", 0)
				break
			}
		}
		// A valid request can race the remote track being removed or rebound.
		return nil
	case frameControl:
		if !json.Valid(payload) {
			return errors.New("control payload must be JSON")
		}
		if b.direct {
			return b.handleLocalDirectControl(ctx, payload)
		}
		var control directControl
		decoded := json.Unmarshal(payload, &control) == nil
		if decoded && (control.Type == "screen-preview-request" || control.Type == "screen-preview-frame" ||
			control.Type == "screen-preview-part") {
			b.tryWritePreview(ctx, payload)
			return nil
		}
		if decoded && control.Type == "publish" && control.Source == "screen" {
			codec, err := parseScreenCodec(control.Codec)
			if err != nil {
				return err
			}
			b.roomBitrateMu.Lock()
			b.roomScreenPublished = control.Enabled
			b.roomTargetBitrate = nil
			b.roomBitrateSent = 0
			b.setScreenCodec(codec)
			b.setScreenPublishing(control.Enabled)
			b.roomBitrateMu.Unlock()
		}
		return b.writeWS(websocket.TextMessage, payload)
	case frameMicrophone, frameScreenAudio:
		if len(payload) == 0 {
			return errors.New("Opus frame is empty")
		}
		target := 0
		if kind == frameScreenAudio {
			target = 1
		}
		return b.writeMediaSample(target, media.Sample{Data: payload, Duration: 20 * time.Millisecond})
	case frameScreenVideo:
		if len(payload) < 7 {
			return errors.New("AV1 temporal unit is empty")
		}
		width := int(binary.BigEndian.Uint16(payload[0:2]))
		height := int(binary.BigEndian.Uint16(payload[2:4]))
		fps := int(binary.BigEndian.Uint16(payload[4:6]))
		if width < 1 || width > 7680 || height < 1 || height > 4320 || fps < 1 || fps > 60 {
			return errors.New("AV1 frame profile is outside supported bounds")
		}
		target := 2
		if target >= b.sourceCount {
			return errors.New("AV1 source is not available in the negotiated profile")
		}
		if len(payload) < 20 || payload[6]&^5 != 0 {
			return errors.New("invalid screen AV1 sample")
		}
		admit := payload[6]&4 != 0
		keyframe := payload[6]&1 != 0
		if admit && len(payload) < 24 {
			return errors.New("invalid acknowledged screen sample")
		}
		targetKbps := binary.BigEndian.Uint32(payload[7:11])
		encodeUs := binary.BigEndian.Uint32(payload[11:15])
		if targetKbps < 1 || targetKbps > 100_000 {
			return errors.New("screen AV1 bitrate or payload is outside supported bounds")
		}
		headerLength := 19
		var admissionID uint32
		if admit {
			admissionID = binary.BigEndian.Uint32(payload[19:23])
			headerLength += 4
		}
		codec := byte(b.activeScreenCodec.Load())
		if codec == 0 {
			codec = videoCodecAV1
		}
		b.queueScreenFrame(screenFrame{data: payload[headerLength:], codec: codec, keyframe: keyframe,
			admissionID: admissionID,
			targetKbps:  targetKbps, fps: fps, encodeUs: int64(encodeUs),
			captureTime: binary.BigEndian.Uint32(payload[15:19])})
		return nil
	case frameCameraLayer:
		if len(payload) < 10 {
			return errors.New("camera layer frame is incomplete")
		}
		width := int(binary.BigEndian.Uint16(payload[0:2]))
		height := int(binary.BigEndian.Uint16(payload[2:4]))
		fps := int(binary.BigEndian.Uint16(payload[4:6]))
		spatial, temporal, flags := payload[6], payload[7], payload[8]
		obu := payload[9:]
		if width < 1 || width > 7680 || height < 1 || height > 4320 || fps < 1 || fps > 60 || spatial > 2 || temporal > 2 || flags&^byte(3) != 0 || ((flags&2) != 0) != (spatial == 2) || len(obu) == 0 {
			return errors.New("camera layer frame metadata is outside supported bounds")
		}
		return b.accumulateCameraLayer(width, height, fps, spatial, temporal, flags, obu)
	default:
		return fmt.Errorf("unsupported Pion client frame kind %d", kind)
	}
}

func (b *bridge) readNotifications(ctx context.Context) {
	defer close(b.signalingDone)
	for {
		messageType, payload, err := b.socket.ReadMessage()
		if err != nil {
			if ctx.Err() == nil {
				log.Printf("signaling websocket closed: %v", err)
			}
			return
		}
		if messageType != websocket.TextMessage {
			log.Printf("ignore non-text signaling notification")
			continue
		}
		if b.receiveRestartReply(ctx, payload) {
			continue
		}
		if b.receiveTURNReply(payload) {
			continue
		}
		var demand directControl
		if json.Unmarshal(payload, &demand) == nil && demand.Type == "video-demand" && demand.Source == "screen" {
			b.setScreenDemand(demand.Enabled)
		}
		if err = enqueue(ctx, b.controls, outputFrame{kind: frameControl, data: payload}); err != nil {
			if ctx.Err() == nil {
				log.Printf("drop signaling notification: %v", err)
			}
			return
		}
	}
}

func (b *bridge) enqueueMedia(ctx context.Context, frame outputFrame) bool {
	if b.directMediaEpoch.Load()&1 != 0 {
		return false
	}
	select {
	case b.outputs <- frame:
		return true
	case <-ctx.Done():
		return false
	default:
		dropped := b.droppedMedia.Add(1)
		if dropped == 1 || dropped%1000 == 0 {
			log.Printf("drop media frame because the Pion client queue is full count=%d", dropped)
		}
		return false
	}
}

func (b *bridge) requestVideoPLI(ctx context.Context, publisherSlot int, source, codec byte, ssrc webrtc.SSRC,
	reason string, rtpTime uint32) {
	if ssrc == 0 || ctx.Err() != nil || publisherSlot < 0 || publisherSlot >= len(b.videoPLIAt) {
		return
	}
	// AV1 screen, H.264 screen and camera are independent RTP streams.
	stream := 0
	trackName := sourceName(source)
	if source == 3 {
		stream = 2
	} else if codec == videoCodecH264 {
		stream = 1
		trackName = "screen-h264"
	}
	now := time.Now()
	b.videoPLIMu.Lock()
	if now.Sub(b.videoPLIAt[publisherSlot][stream]) < videoPLIInterval {
		b.videoPLIMu.Unlock()
		return
	}
	b.videoPLIAt[publisherSlot][stream] = now
	b.videoPLIMu.Unlock()
	if err := b.peer.WriteRTCP([]rtcp.Packet{&rtcp.PictureLossIndication{MediaSSRC: uint32(ssrc)}}); err != nil {
		if source == 2 {
			log.Printf("screen PLI publisher=%d source=%s reason=%s rtpTime=%d action=failed error=%v",
				publisherSlot, trackName, reason, rtpTime, err)
			b.emitScreenPLIEvent(ctx, publisherSlot, reason, "pliFailed", rtpTime)
		} else {
			log.Printf("request video keyframe publisher=%d: %v", publisherSlot, err)
		}
		return
	}
	if source == 2 {
		log.Printf("screen PLI publisher=%d source=%s reason=%s rtpTime=%d action=sent", publisherSlot,
			trackName, reason, rtpTime)
		b.emitScreenPLIEvent(ctx, publisherSlot, reason, "pliSent", rtpTime)
	}
}

func (b *bridge) emitScreenPLIEvent(ctx context.Context, publisherSlot int, reason, action string, rtpTime uint32) {
	data := mustJSON(struct {
		Type          string `json:"type"`
		Source        string `json:"source"`
		Reason        string `json:"reason"`
		Action        string `json:"action"`
		PublisherSlot int    `json:"publisherSlot"`
		RTPTime       uint32 `json:"rtpTime,omitempty"`
	}{"screen-keyframe", "screen", reason, action, publisherSlot, rtpTime})
	select {
	case b.controls <- outputFrame{kind: frameControl, data: data}:
	case <-ctx.Done():
	default:
		log.Printf("drop screen keyframe diagnostic publisher=%d reason=%s action=%s rtpTime=%d", publisherSlot, reason, action, rtpTime)
	}
}

func (b *bridge) readPLI(ctx context.Context) {
	for _, sender := range b.peer.GetSenders() {
		track := sender.Track()
		if track == nil {
			continue
		}
		source := -1
		if track.Kind() == webrtc.RTPCodecTypeVideo {
			source = 0
			if track.ID() == "camera" {
				source = 1
			}
		} else if b.senderBandwidth == nil {
			continue
		}
		b.startWorker(func() { b.readFeedback(ctx, sender, source) })
	}
}

func (b *bridge) startWorker(work func()) bool {
	b.workerMu.Lock()
	if b.closing {
		b.workerMu.Unlock()
		return false
	}
	b.workers.Add(1)
	b.workerMu.Unlock()
	go func() {
		defer b.workers.Done()
		work()
	}()
	return true
}

func (b *bridge) waitForICE(ctx context.Context) error {
	select {
	case err := <-b.connected:
		if err != nil {
			return err
		}
		state := b.peer.ICEConnectionState()
		if state != webrtc.ICEConnectionStateConnected && state != webrtc.ICEConnectionStateCompleted {
			return fmt.Errorf("ICE left the connected state before readiness: %s", state.String())
		}
		return nil
	case <-ctx.Done():
		return ctx.Err()
	case err := <-b.failed:
		return err
	case <-time.After(30 * time.Second):
		return errors.New("ICE connection timed out")
	}
}

// Only the input loop schedules previews. Bound the queue to one fragmented
// snapshot and a request. A missing part simply expires at the receiver.
func (b *bridge) tryWritePreview(ctx context.Context, payload []byte) {
	if len(payload) > 4096 || ctx.Err() != nil || b.restarting.Load() {
		return
	}
	if b.previewWrites == nil {
		b.previewWrites = make(chan inputFrame, 19)
		if !b.startWorker(func() { b.writePreviews(ctx) }) {
			return
		}
	}
	select {
	case b.previewWrites <- inputFrame{payload: payload, queuedAt: time.Now()}:
	default:
	}
}

func (b *bridge) writePreviews(ctx context.Context) {
	for {
		select {
		case <-ctx.Done():
			return
		case frame := <-b.previewWrites:
			if !b.acquirePreviewWrite(ctx, frame.queuedAt) {
				continue
			}
			err := b.writeWSLocked(websocket.TextMessage, frame.payload)
			b.writeMu.Unlock()
			if err != nil {
				select {
				case b.failed <- err:
				case <-ctx.Done():
				default:
				}
				return
			}
		}
	}
}

// Only this background worker may retry. Yield to queued signaling between
// parts without losing a whole snapshot to a short control write.
func (b *bridge) acquirePreviewWrite(ctx context.Context, queuedAt time.Time) bool {
	for ctx.Err() == nil && !b.restarting.Load() && time.Since(queuedAt) < time.Second {
		if b.signalingWrites.Load() == 0 && b.writeMu.TryLock() {
			return true
		}
		select {
		case <-ctx.Done():
			return false
		case <-time.After(5 * time.Millisecond):
		}
	}
	return false
}

func (b *bridge) writeWS(messageType int, payload []byte) error {
	b.signalingWrites.Add(1)
	defer b.signalingWrites.Add(-1)
	b.writeMu.Lock()
	defer b.writeMu.Unlock()
	return b.writeWSLocked(messageType, payload)
}

func (b *bridge) writeWSLocked(messageType int, payload []byte) error {
	_ = b.socket.SetWriteDeadline(time.Now().Add(10 * time.Second))
	return b.socket.WriteMessage(messageType, payload)
}

func (b *bridge) shutdown() {
	b.closeOnce.Do(func() {
		b.workerMu.Lock()
		b.closing = true
		b.workerMu.Unlock()
		if b.stop != nil {
			b.stop()
		}
		_ = b.peer.Close()
		if b.socket != nil {
			_ = b.socket.Close()
		}
		if b.stopSocketWatcher != nil {
			b.stopSocketWatcher()
		}
		log.Printf("media bridge stopped slot=%d", b.slot)
	})
}

func signalingURL(value string) (string, error) {
	parsed, err := url.Parse(value)
	if err != nil || parsed.Host == "" || parsed.User != nil || parsed.RawQuery != "" || parsed.ForceQuery || parsed.Fragment != "" {
		return "", errors.New("invalid signaling URL")
	}
	switch parsed.Scheme {
	case "http":
		parsed.Scheme = "ws"
	case "https":
		parsed.Scheme = "wss"
	case "ws", "wss":
	default:
		return "", errors.New("signaling URL must use http, https, ws, or wss")
	}
	if parsed.Path == "" || parsed.Path == "/" {
		parsed.Path = "/sfu/rtc"
	} else if parsed.Path != "/sfu/rtc" || parsed.RawPath != "" {
		return "", errors.New("signaling URL path must be /sfu/rtc")
	}
	return parsed.String(), nil
}

func dispatchOutputs(controls <-chan outputFrame, mediaFrames <-chan outputFrame, events chan<- outputFrame, stop <-chan struct{}, done chan<- struct{}) {
	defer close(done)
	deliver := func(frame outputFrame) bool {
		if len(frame.data)+1 > maxFrameBytes {
			log.Printf("drop oversized output frame kind=%d length=%d", frame.kind, len(frame.data)+1)
			return true
		}
		select {
		case events <- frame:
			return true
		case <-stop:
			return false
		}
	}
	for controls != nil || mediaFrames != nil {
		select {
		case frame, open := <-controls:
			if !open {
				controls = nil
				continue
			}
			if !deliver(frame) {
				return
			}
			continue
		default:
		}
		select {
		case frame, open := <-controls:
			if !open {
				controls = nil
				continue
			}
			if !deliver(frame) {
				return
			}
		case frame, open := <-mediaFrames:
			if !open {
				mediaFrames = nil
				continue
			}
			if !deliver(frame) {
				return
			}
		}
	}
}

func enqueue(ctx context.Context, output chan<- outputFrame, frame outputFrame) error {
	timer := time.NewTimer(5 * time.Second)
	defer timer.Stop()
	select {
	case output <- frame:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return errors.New("Pion client output queue remained full for five seconds")
	}
}

func mustJSON(value any) []byte {
	data, err := json.Marshal(value)
	if err != nil {
		panic(err)
	}
	return data
}
