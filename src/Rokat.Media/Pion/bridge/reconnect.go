package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"time"

	"github.com/gorilla/websocket"
	"github.com/pion/webrtc/v4"
	"github.com/pion/webrtc/v4/pkg/media"
)

const (
	frameConnectivity      byte = 17
	mediaICERestartTimeout      = 25 * time.Second
)

type restartMessage struct {
	Type               string             `json:"type"`
	Offer              string             `json:"offer,omitempty"`
	Answer             string             `json:"answer,omitempty"`
	ICEServers         []webrtc.ICEServer `json:"iceServers,omitempty"`
	ICETransportPolicy string             `json:"iceTransportPolicy,omitempty"`
}

func (b *bridge) queueICERestart(requested bool) {
	if requested {
		b.restartRequested.Store(true)
	}
	select {
	case b.restartNeeded <- struct{}{}:
	default:
	}
}

// Recovery takes priority even when the renewal deadline has already passed.
func (b *bridge) nextICEAction(ctx context.Context, policy *turnRenewPolicy) (turnRenewAction, string) {
	for {
		select {
		case <-ctx.Done():
			return turnStop, ""
		case <-b.signalingDone:
			return turnStop, ""
		case <-b.restartNeeded:
			return turnRecover, ""
		default:
		}
		relay := b.selectedTURNRelay()
		action, wake := policy.plan(time.Now(), relay)
		if action != turnWait {
			return action, relay
		}
		var deadline <-chan time.Time
		if !wake.IsZero() {
			deadline = time.After(time.Until(wake))
		}
		select {
		case <-ctx.Done():
			return turnStop, ""
		case <-b.signalingDone:
			return turnStop, ""
		case <-b.restartNeeded:
			return turnRecover, ""
		case <-b.turnPairChanged:
		case <-deadline:
		}
	}
}

func (b *bridge) maintainICE(ctx context.Context) {
	policy := turnRenewPolicy{due: time.Now().Add(turnRenewInterval)}
	var requestID int64
	for {
		action, relay := b.nextICEAction(ctx, &policy)
		switch action {
		case turnStop:
			return
		case turnRequest:
			requestID++
			status, interrupted := b.renewTURN(ctx, requestID, relay)
			if interrupted || policy.complete(time.Now(), relay, b.selectedTURNRelay(), status) != turnRestart {
				continue
			}
		}
		scheduled := action != turnRecover
		requested := scheduled || b.restartRequested.Swap(false)
		// Allow a transient interface stall to recover before rotating ICE credentials.
		timer := time.NewTimer(1200 * time.Millisecond)
		select {
		case <-ctx.Done():
			timer.Stop()
			return
		case <-b.signalingDone:
			timer.Stop()
			return
		case <-timer.C:
		}
		state := b.peer.ICEConnectionState()
		if !requested && state != webrtc.ICEConnectionStateDisconnected && state != webrtc.ICEConnectionStateFailed {
			continue
		}
		// A scheduled fallback must never restart a different selected route.
		if scheduled && b.selectedTURNRelay() != relay {
			continue
		}
		if err := b.restartICE(ctx); err != nil {
			select {
			case b.failed <- err:
			case <-ctx.Done():
			default:
			}
			return
		}
		policy = turnRenewPolicy{due: time.Now().Add(turnRenewInterval)}
	}
}

func (b *bridge) restartICE(ctx context.Context) error {
	b.restarting.Store(true)
	b.clearRoomTargetBitrate()
	b.resetScreenPacer()
	defer func() {
		b.restarting.Store(false)
		b.resetScreenPacer()
	}()
	b.cameraRestartGeneration.Add(1)
	b.cameraNeedsKeyframe.Store(true)
	if b.cameraTrack != nil {
		if err := enqueue(ctx, b.controls, outputFrame{kind: frameVideoKeyframe, data: []byte{3}}); err != nil {
			return fmt.Errorf("request camera keyframe before ICE restart: %w", err)
		}
	}
	attempt, cancel := context.WithTimeout(ctx, mediaICERestartTimeout)
	defer cancel()
	if err := enqueue(attempt, b.controls, outputFrame{kind: frameConnectivity, data: []byte{0}}); err != nil {
		return err
	}
	if err := b.refreshICEServers(attempt); err != nil {
		return err
	}
	offer, err := b.peer.CreateOffer(&webrtc.OfferOptions{ICERestart: true})
	if err != nil {
		return errors.New("could not start ICE restart")
	}
	gathered := webrtc.GatheringCompletePromise(b.peer)
	if err := b.peer.SetLocalDescription(offer); err != nil {
		return errors.New("could not set ICE restart offer")
	}
	select {
	case <-gathered:
	case <-attempt.Done():
		return attempt.Err()
	}
	local := b.peer.LocalDescription()
	if local == nil {
		return errors.New("ICE restart offer is unavailable")
	}
	request := mustJSON(restartMessage{Type: "ice-restart", Offer: sanitizePublicSDP(local.SDP, b.policy)})
	if err := b.writeWS(websocket.TextMessage, request); err != nil {
		return errors.New("could not signal ICE restart")
	}
	select {
	case response := <-b.restartReply:
		if response.Type != "ice-restart" || response.Answer == "" || b.peer.SetRemoteDescription(webrtc.SessionDescription{
			Type: webrtc.SDPTypeAnswer, SDP: response.Answer,
		}) != nil {
			return errors.New("ICE restart was rejected")
		}
	case <-attempt.Done():
		return attempt.Err()
	}

	poll := time.NewTicker(100 * time.Millisecond)
	defer poll.Stop()
	for {
		state := b.peer.ICEConnectionState()
		if state == webrtc.ICEConnectionStateConnected || state == webrtc.ICEConnectionStateCompleted {
			return enqueue(attempt, b.controls, outputFrame{kind: frameConnectivity, data: []byte{1}})
		}
		select {
		case <-poll.C:
		case <-attempt.Done():
			return attempt.Err()
		}
	}
}

func (b *bridge) receiveRestartReply(ctx context.Context, payload []byte) bool {
	var message restartMessage
	if json.Unmarshal(payload, &message) != nil || (message.Type != "ice-restart" && message.Type != "ice-config") {
		return false
	}
	select {
	case b.restartReply <- message:
	case <-ctx.Done():
	default:
	}
	return true
}

func (b *bridge) refreshICEServers(ctx context.Context) error {
	if err := b.writeWS(websocket.TextMessage, mustJSON(restartMessage{Type: "ice-config"})); err != nil {
		return errors.New("could not refresh ICE credentials")
	}
	select {
	case response := <-b.restartReply:
		if response.Type != "ice-config" {
			return errors.New("unexpected ICE configuration reply")
		}
		next, err := buildICEConfiguration(roomGreeting{
			ICEServers: response.ICEServers, ICETransportPolicy: response.ICETransportPolicy,
		}, b.policy)
		if err != nil {
			return err
		}
		current := b.peer.GetConfiguration()
		current.ICEServers = next.ICEServers
		current.ICETransportPolicy = next.ICETransportPolicy
		return b.peer.SetConfiguration(current)
	case <-ctx.Done():
		return ctx.Err()
	}
}

func (b *bridge) transportReadyForMedia() bool {
	state := b.peer.ICEConnectionState()
	return b.directMediaEpoch.Load()&1 == 0 && !b.restarting.Load() &&
		(state == webrtc.ICEConnectionStateConnected || state == webrtc.ICEConnectionStateCompleted)
}

func (b *bridge) writeMediaSample(target int, sample media.Sample) error {
	if !b.transportReadyForMedia() {
		return nil
	}
	err := b.tracks[target].WriteSample(sample)
	if err != nil && !b.transportReadyForMedia() {
		return nil
	}
	if err == nil && b.direct && b.senderBandwidth != nil && target < 2 {
		b.senderBandwidth.recordAudioSample(target, sample, time.Now())
	}
	return err
}
