package main

import (
	"context"
	"encoding/json"
	"fmt"
	"log"
	"net"
	"time"

	"github.com/gorilla/websocket"
	"github.com/pion/webrtc/v4"
)

const (
	turnRenewInterval = 45 * time.Minute
	turnRenewRetry    = time.Minute
	turnRenewTimeout  = 8 * time.Second
)

type turnRenewMessage struct {
	Type      string `json:"type"`
	RequestID int64  `json:"requestId"`
	Relay     string `json:"relay,omitempty"`
	Status    string `json:"status,omitempty"`
}

type turnRenewAttempt struct {
	id    int64
	reply chan string
}

// turnRenewPolicy tracks the last renewed allocation across direct routes and
// transiently missing pairs. Retry deadlines apply to the affected allocation.
type turnRenewPolicy struct {
	due          time.Time
	renewedRelay string
	retryRelay   string
}

type turnRenewAction int

const (
	turnWait turnRenewAction = iota
	turnRequest
	turnRestart
	turnRecover
	turnStop
)

func (p *turnRenewPolicy) plan(now time.Time, relay string) (turnRenewAction, time.Time) {
	if !now.Before(p.due) && relay == "" {
		return turnWait, time.Time{}
	}
	if isIPv4TURNRelay(relay) &&
		p.renewedRelay != "" && relay != p.renewedRelay && relay != p.retryRelay {
		return turnRequest, time.Time{}
	}
	if now.Before(p.due) {
		return turnWait, p.due
	}
	if isIPv4TURNRelay(relay) {
		return turnRequest, time.Time{}
	}
	return turnRestart, time.Time{}
}

func isIPv4TURNRelay(relay string) bool {
	host, _, err := net.SplitHostPort(relay)
	return err == nil && net.ParseIP(host).To4() != nil
}

func (p *turnRenewPolicy) renewed(now time.Time, relay string) {
	p.renewedRelay = relay
	p.retryRelay = ""
	p.due = now.Add(turnRenewInterval)
}

func (p *turnRenewPolicy) retry(now time.Time, relay string) {
	p.retryRelay = relay
	p.due = now.Add(turnRenewRetry)
}

func (p *turnRenewPolicy) complete(now time.Time, relay, selected, status string) turnRenewAction {
	if relay != selected {
		return turnWait
	}
	switch status {
	case "renewed":
		p.renewed(now, relay)
		log.Print("TURN allocation renewed")
	case "unsupported":
		log.Print("TURN renewal unsupported; using ICE restart")
		return turnRestart
	default:
		p.retry(now, relay)
		log.Print("TURN renewal deferred; retaining current route")
	}
	return turnWait
}

func (b *bridge) notifyTURNPairChanged() {
	select {
	case b.turnPairChanged <- struct{}{}:
	default:
	}
}

func (b *bridge) selectedTURNRelay() string {
	state := b.peer.ICEConnectionState()
	if state != webrtc.ICEConnectionStateConnected && state != webrtc.ICEConnectionStateCompleted {
		return ""
	}
	pair, err := b.peer.SCTP().Transport().ICETransport().GetSelectedCandidatePair()
	if err != nil {
		return ""
	}
	return turnRelayAddress(pair)
}

func turnRelayAddress(pair *webrtc.ICECandidatePair) string {
	if pair == nil || pair.Local == nil || pair.Local.Typ != webrtc.ICECandidateTypeRelay {
		return ""
	}
	ip := net.ParseIP(pair.Local.Address)
	if ip == nil || pair.Local.Port == 0 {
		return ""
	}
	return net.JoinHostPort(ip.String(), fmt.Sprint(pair.Local.Port))
}

// renewTURN leaves media untouched. Each request owns its reply channel so
// that a late or duplicate reply cannot fill the next request's mailbox.
func (b *bridge) renewTURN(ctx context.Context, id int64, relay string) (string, bool) {
	if ctx.Err() != nil {
		return "", true
	}
	pending := &turnRenewAttempt{id: id, reply: make(chan string, 1)}
	b.turnRenewPending.Store(pending)
	defer b.turnRenewPending.Store(nil)
	if err := b.writeWS(websocket.TextMessage, mustJSON(turnRenewMessage{
		Type: "turn-renew", RequestID: id, Relay: relay,
	})); err != nil {
		return "retry", false
	}
	select {
	case <-ctx.Done():
		return "", true
	case <-b.signalingDone:
		return "", true
	case <-b.restartNeeded:
		// nextICEAction consumes this event before planning another renewal.
		b.queueICERestart(false)
		return "", true
	case status := <-pending.reply:
		return status, false
	case <-time.After(turnRenewTimeout):
		return "retry", false
	}
}

func (b *bridge) receiveTURNReply(payload []byte) bool {
	var message turnRenewMessage
	if json.Unmarshal(payload, &message) != nil || message.Type != "turn-renew" {
		return false
	}
	if pending := b.turnRenewPending.Load(); pending != nil && message.RequestID == pending.id {
		select {
		case pending.reply <- message.Status:
		default:
		}
	}
	return true
}
