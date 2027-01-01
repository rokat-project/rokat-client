package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"sync/atomic"
	"time"

	"github.com/gorilla/websocket"
	"github.com/pion/webrtc/v4"
)

const maxICECandidates = 128

type candidateSignal struct {
	Type      string                   `json:"type"`
	Candidate *webrtc.ICECandidateInit `json:"candidate"`
}

func (b *bridge) exchangeInitialICE(ctx context.Context) error {
	ctx, cancel := context.WithTimeout(ctx, 18*time.Second)
	defer cancel()
	updates := make(chan candidateSignal, maxICECandidates)
	var complete, overflow atomic.Bool
	b.peer.OnICECandidate(func(local *webrtc.ICECandidate) {
		if complete.Load() {
			return
		}
		message := candidateSignal{Type: "ice-candidate"}
		if local == nil {
			complete.Store(true)
		} else {
			candidate := local.ToJSON()
			sanitized, ok := sanitizePublicCandidate(candidate.Candidate, b.policy)
			if !ok {
				return
			}
			candidate.Candidate = sanitized
			message.Candidate = &candidate
		}
		select {
		case updates <- message:
		case <-ctx.Done():
		default:
			overflow.Store(true)
		}
	})
	offer, err := b.peer.CreateOffer(nil)
	if err != nil {
		return fmt.Errorf("create initial offer: %w", err)
	}
	if err = b.peer.SetLocalDescription(offer); err != nil {
		return fmt.Errorf("apply initial offer: %w", err)
	}
	if err = b.writeWS(websocket.TextMessage, mustJSON(offerRequest{Slot: b.slot, Offer: sanitizePublicSDP(offer.SDP, b.policy), Trickle: true})); err != nil {
		return errors.New("send initial ICE offer")
	}
	deadline, _ := ctx.Deadline()
	if err = b.socket.SetReadDeadline(deadline); err != nil {
		return err
	}
	defer func() { _ = b.socket.SetReadDeadline(time.Time{}) }()
	sent := make(chan error, 1)
	go func() {
		err := b.sendInitialCandidates(ctx, updates, &overflow)
		if err != nil {
			_ = b.socket.Close()
		}
		sent <- err
	}()

	if err = b.receiveInitialCandidates(); err != nil {
		cancel()
		_ = b.socket.Close()
		<-sent
		return err
	}
	return <-sent
}

func (b *bridge) sendInitialCandidates(ctx context.Context, updates <-chan candidateSignal, overflow *atomic.Bool) error {
	for index := 0; index < maxICECandidates; index++ {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case update := <-updates:
			if overflow.Load() {
				return errors.New("local ICE candidate limit exceeded")
			}
			if err := b.writeWS(websocket.TextMessage, mustJSON(update)); err != nil {
				return errors.New("send ICE candidate")
			}
			if update.Candidate == nil {
				return nil
			}
		}
	}
	return errors.New("local ICE candidate limit exceeded")
}

func (b *bridge) receiveInitialCandidates() error {
	messageType, answerBytes, err := b.socket.ReadMessage()
	if err != nil || messageType != websocket.TextMessage {
		return errors.New("read initial ICE answer")
	}
	var answer answerResponse
	if err = json.Unmarshal(answerBytes, &answer); err != nil || answer.Answer == "" {
		return errors.New("invalid ICE answer")
	}
	if err = b.peer.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: answer.Answer}); err != nil {
		return fmt.Errorf("apply initial answer: %w", err)
	}
	for index := 0; index < maxICECandidates; index++ {
		messageType, encoded, err := b.socket.ReadMessage()
		if err != nil || messageType != websocket.TextMessage || len(encoded) > 4096 {
			return errors.New("read remote ICE candidate")
		}
		var update candidateSignal
		if err = json.Unmarshal(encoded, &update); err != nil || update.Type != "ice-candidate" {
			return errors.New("invalid remote ICE candidate")
		}
		if update.Candidate == nil {
			return b.peer.AddICECandidate(webrtc.ICECandidateInit{})
		}
		if err = b.peer.AddICECandidate(*update.Candidate); err != nil {
			return errors.New("apply remote ICE candidate")
		}
	}
	return errors.New("remote ICE candidate limit exceeded")
}
