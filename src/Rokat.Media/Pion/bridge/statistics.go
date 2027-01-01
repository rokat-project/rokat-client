package main

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"math"
	"slices"
	"strings"
	"time"

	"github.com/pion/rtcp"
	"github.com/pion/webrtc/v4"
	"rokat.local/pion-desktop-bridge/internal/transportfeedback"
)

const (
	frameStatistics     byte = 16
	frameRoomBitrateCut byte = 36
)

type transportStatistics struct {
	NetworkEpoch      uint32                      `json:"networkEpoch"`
	NetworkSamples    []transportfeedback.Sample  `json:"networkSamples,omitempty"`
	ICEState          string                      `json:"iceState"`
	DTLSState         string                      `json:"dtlsState"`
	Pair              *pairStatistics             `json:"pair"`
	Streams           []streamStatistics          `json:"streams"`
	Dropped           uint64                      `json:"dropped"`
	VideoLoss         *float64                    `json:"videoLoss"`
	ScreenLoss        *float64                    `json:"screenLoss,omitempty"`
	ScreenTargetKbps  *uint32                     `json:"screenTargetKbps,omitempty"`
	ScreenTargetAgeMs *float64                    `json:"screenTargetAgeMs,omitempty"`
	ScreenBandwidth   *screenBandwidthDiagnostics `json:"screenBandwidth,omitempty"`
	ScreenFrames      []screenFrameEvent          `json:"screenFrames,omitempty"`
}

type screenBandwidthDiagnostics struct {
	FeedbackAgeMs    *float64 `json:"feedbackAgeMs,omitempty"`
	AudioRateKbps    *int     `json:"audioRateKbps"`
	AudioReserveKbps *int     `json:"audioReserveKbps"`
}

type videoLossSample struct {
	at      time.Time
	percent float64
}

type roomBitrateSample struct {
	bitrateKbps uint32
	at          time.Time
}

func (b *bridge) readFeedback(ctx context.Context, sender *webrtc.RTPSender, source int) {
	parameters := sender.GetParameters()
	if len(parameters.Encodings) == 0 {
		return
	}
	ssrc := uint32(parameters.Encodings[0].SSRC)
	var lastScreenRequest time.Time
	for {
		packets, _, err := sender.ReadRTCP()
		if err != nil {
			return
		}
		for _, packet := range packets {
			if source < 0 {
				continue
			}
			track := sender.Track()
			if source == 0 && track != nil && !b.isActiveScreenSender(track.ID()) {
				continue
			}
			if remb, ok := packet.(*rtcp.ReceiverEstimatedMaximumBitrate); ok && !b.direct && source == 0 && track != nil &&
				remb.SenderSSRC != 0 && remb.Bitrate >= 1000 && !math.IsInf(float64(remb.Bitrate), 0) &&
				slices.Contains(remb.SSRCs, ssrc) {
				bitrate := uint32(math.Min(maximumScreenKbps, math.Round(float64(remb.Bitrate)/1000)))
				b.recordRoomTargetBitrate(track.ID(), bitrate, time.Now())
			}
			if pli, ok := packet.(*rtcp.PictureLossIndication); ok && pli.MediaSSRC == ssrc {
				frame := outputFrame{kind: frameVideoKeyframe, data: []byte{3}}
				if source == 0 {
					now := time.Now()
					if now.Sub(lastScreenRequest) < videoPLIInterval {
						continue
					}
					lastScreenRequest = now
					frame = managedScreenKeyframe("remotePli")
				}
				if err := enqueue(ctx, b.controls, frame); err != nil {
					return
				}
			}
			var reports []rtcp.ReceptionReport
			switch packet := packet.(type) {
			case *rtcp.ReceiverReport:
				reports = packet.Reports
			case *rtcp.SenderReport:
				reports = packet.Reports
			}
			for _, report := range reports {
				if report.SSRC == ssrc {
					now := time.Now()
					loss := 100 * float64(report.FractionLost) / 256
					b.videoLoss[source].Store(&videoLossSample{now, loss})
				}
			}
		}
	}
}

func (b *bridge) isActiveScreenSender(trackID string) bool {
	activeCodec := byte(b.activeScreenCodec.Load())
	if activeCodec == 0 {
		activeCodec = videoCodecAV1
	}
	switch {
	case strings.HasPrefix(trackID, "screen-h264"):
		return activeCodec == videoCodecH264
	case strings.HasPrefix(trackID, "screen-av1"):
		return activeCodec == videoCodecAV1
	default:
		return true
	}
}

type pairStatistics struct {
	Generation      uint64   `json:"generation"`
	State           string   `json:"state"`
	Nominated       bool     `json:"nominated"`
	Local           string   `json:"local"`
	Remote          string   `json:"remote"`
	Protocol        string   `json:"protocol"`
	RelayProtocol   string   `json:"relayProtocol,omitempty"`
	RTT             *float64 `json:"rtt"`
	PacketsSent     uint32   `json:"packetsSent"`
	PacketsReceived uint32   `json:"packetsReceived"`
	BytesSent       uint64   `json:"bytesSent"`
	BytesReceived   uint64   `json:"bytesReceived"`
}

// selectedPairHistory belongs to the single statistics writer for this connection.
// Only the sequence number crosses the bridge, never the candidate IDs or endpoints.
type selectedPairHistory struct {
	localID, remoteID string
	generation        uint64
}

func (h *selectedPairHistory) sample(stats webrtc.ICECandidatePairStats, report webrtc.StatsReport) *pairStatistics {
	// A newly selected pair may not be present in the preceding stats report yet.
	// Never combine its counters with another pair's candidate types.
	local, hasLocal := report[stats.LocalCandidateID].(webrtc.ICECandidateStats)
	remote, hasRemote := report[stats.RemoteCandidateID].(webrtc.ICECandidateStats)
	if !hasLocal || !hasRemote || stats.LocalCandidateID == "" || stats.RemoteCandidateID == "" {
		return nil
	}
	if h.localID != stats.LocalCandidateID || h.remoteID != stats.RemoteCandidateID {
		h.localID, h.remoteID = stats.LocalCandidateID, stats.RemoteCandidateID
		h.generation++
	}
	pair := &pairStatistics{
		Generation: h.generation, State: string(stats.State), Nominated: stats.Nominated,
		Local: local.CandidateType.String(), Remote: remote.CandidateType.String(),
		Protocol: local.Protocol, RelayProtocol: local.RelayProtocol,
		PacketsSent: stats.PacketsSent, PacketsReceived: stats.PacketsReceived,
		BytesSent: stats.BytesSent, BytesReceived: stats.BytesReceived,
	}
	if stats.ResponsesReceived > 0 && stats.CurrentRoundTripTime >= 0 {
		rtt := stats.CurrentRoundTripTime * 1000
		if !math.IsInf(rtt, 0) && !math.IsNaN(rtt) {
			pair.RTT = &rtt
		}
	}
	return pair
}

type streamStatistics struct {
	Track   string  `json:"track"`
	SSRC    uint32  `json:"ssrc"`
	Packets uint32  `json:"packets"`
	Lost    int32   `json:"lost"`
	Jitter  float64 `json:"jitter"`
}

func (b *bridge) recordRoomTargetBitrate(trackID string, bitrate uint32, now time.Time) {
	b.roomBitrateMu.Lock()
	defer b.roomBitrateMu.Unlock()
	if !b.roomScreenPublished || b.restarting.Load() || !b.isActiveScreenSender(trackID) {
		return
	}
	b.roomTargetBitrate = &roomBitrateSample{bitrate, now}
	// Compare with the last queued target, since several REMBs can arrive before the writer wakes.
	if b.roomBitrateSent == 0 || bitrate < b.roomBitrateSent {
		select {
		case b.roomBitrateCuts <- struct{}{}:
		default:
		}
	}
}

func (b *bridge) clearRoomTargetBitrate() {
	b.roomBitrateMu.Lock()
	b.roomTargetBitrate = nil
	b.roomBitrateSent = 0
	b.roomBitrateMu.Unlock()
}

func (b *bridge) writeStatistics(ctx context.Context) {
	timer := time.NewTicker(time.Second)
	defer timer.Stop()
	var pairs selectedPairHistory
	b.tryWriteStatistics(b.collectStatistics(&pairs))
	for {
		select {
		case <-timer.C:
			b.tryWriteStatistics(b.collectStatistics(&pairs))
		case <-b.roomBitrateCuts:
			for !b.tryWriteRoomBitrateCut() {
				// Backpressure delays this writer without blocking incoming RTCP.
				select {
				case <-time.After(time.Millisecond):
				case <-ctx.Done():
					return
				}
			}
		case <-ctx.Done():
			return
		}
	}
}

func (b *bridge) tryWriteRoomBitrateCut() bool {
	b.roomBitrateMu.Lock()
	defer b.roomBitrateMu.Unlock()
	sample := b.roomTargetBitrate
	if sample == nil || time.Since(sample.at) >= screenFeedbackLifetime ||
		(b.roomBitrateSent != 0 && sample.bitrateKbps >= b.roomBitrateSent) {
		return true
	}
	// Use the same writer as periodic reports so a queued older report cannot undo a cut.
	select {
	case b.controls <- outputFrame{kind: frameRoomBitrateCut, data: binary.BigEndian.AppendUint32(nil, sample.bitrateKbps)}:
		b.roomBitrateSent = sample.bitrateKbps
		return true
	default:
		return false
	}
}

func (b *bridge) tryWriteStatistics(report transportStatistics) {
	b.roomBitrateMu.Lock()
	defer b.roomBitrateMu.Unlock()
	var bitrate uint32
	if sample := b.roomTargetBitrate; sample != nil && time.Since(sample.at) < screenFeedbackLifetime {
		bitrate = sample.bitrateKbps
		age := max(0, time.Since(sample.at).Seconds()*1000)
		report.ScreenTargetKbps = &sample.bitrateKbps
		report.ScreenTargetAgeMs = &age
	}
	if jsonBytes, err := json.Marshal(report); err == nil {
		// Periodic telemetry remains droppable when the control queue is full.
		select {
		case b.controls <- outputFrame{kind: frameStatistics, data: jsonBytes}:
			b.roomBitrateSent = bitrate
		default:
		}
	}
}

func (b *bridge) collectStatistics(pairs *selectedPairHistory) transportStatistics {
	dtls := b.peer.SCTP().Transport()
	ice := dtls.ICETransport()
	report := b.peer.GetStats()
	out := transportStatistics{
		ICEState: b.peer.ICEConnectionState().String(), DTLSState: dtls.State().String(),
		Streams: make([]streamStatistics, 0), Dropped: b.droppedMedia.Load(),
		ScreenFrames: b.takeScreenFrames(),
	}
	now := time.Now()
	for index := range b.videoLoss {
		if sample := b.videoLoss[index].Load(); sample != nil && now.Sub(sample.at) < screenFeedbackLifetime {
			if out.VideoLoss == nil || sample.percent > *out.VideoLoss {
				out.VideoLoss = &sample.percent
			}
			if index == 0 {
				out.ScreenLoss = &sample.percent
			}
		}
	}
	if b.senderBandwidth != nil {
		b.senderBandwidth.report(now, &out)
	}
	if stats, ok := ice.GetSelectedCandidatePairStats(); ok {
		out.Pair = pairs.sample(stats, report)
	}

	tracks := make(map[webrtc.SSRC]string)
	for _, receiver := range b.peer.GetReceivers() {
		if track := receiver.Track(); track != nil {
			tracks[track.SSRC()] = track.ID()
		}
	}
	for _, item := range report {
		inbound, ok := item.(webrtc.InboundRTPStreamStats)
		if !ok {
			continue
		}
		track, exists := tracks[inbound.SSRC]
		if exists && !math.IsNaN(inbound.Jitter) && !math.IsInf(inbound.Jitter, 0) {
			out.Streams = append(out.Streams, streamStatistics{
				Track: track, SSRC: uint32(inbound.SSRC), Packets: inbound.PacketsReceived,
				Lost: inbound.PacketsLost, Jitter: inbound.Jitter * 1000,
			})
		}
	}
	return out
}
