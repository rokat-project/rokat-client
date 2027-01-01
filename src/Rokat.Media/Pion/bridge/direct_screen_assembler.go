package main

import (
	"context"
	"errors"
	"log"
	"net"
	"strings"
	"time"

	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
	"github.com/pion/webrtc/v4"
)

const (
	directScreenRepairWait       = 150 * time.Millisecond
	directScreenRepairPoll       = 25 * time.Millisecond
	directScreenEarlyPLIWait     = 40 * time.Millisecond
	directScreenMaxReorder       = 8192
	maxRetainedAV1FrameBytes     = 256 * 1024
	directScreenSevereGapPackets = 3
	directScreenPLIRetryBase     = 500 * time.Millisecond
	directScreenLostKeyRetry     = videoPLIInterval + 50*time.Millisecond
	directScreenPLIRetryMax      = 3 * time.Second
	directScreenPLIMaxRetries    = 3
	av1Continuation              = 0x80
	av1NewSequence               = 0x08
	h264NALUTypeMask             = 0x1f
	h264STAPAType                = 24
	h264FUAType                  = 28
	h264IDRType                  = 5
	h264SPSNALUType              = 7
	h264PPSNALUType              = 8
	h264FUStart                  = 0x80
	h264FUEnd                    = 0x40
)

type screenRTPPacket struct {
	packet *rtp.Packet
	at     time.Time
}

type bufferedScreenKeyframe struct {
	start       uint16
	marker      uint16
	packetCount int
	hasStart    bool
	hasMarker   bool
	checked     bool
}

type h264FragmentState struct {
	open       bool
	naluType   byte
	naluRefIDC byte
}

type receivedScreenFrame struct {
	timestamp    uint32
	keyframe     bool
	first, last  time.Time
	packets      int
	payloadBytes int
	discarded    int
	data         []byte
}

// screenFrameAssembler restores RTP order and releases each complete AV1 temporal unit at its marker.
type screenFrameAssembler struct {
	pending           map[uint16]screenRTPPacket
	next              uint16
	haveSequence      bool
	synchronized      bool
	awaitKeyframe     bool
	gapSince          time.Time
	progressAt        time.Time
	earlyPLIRequested bool
	retryOnResume     bool
	resumeRetryUsed   bool
	recoveryActive    bool
	recoveryTimestamp uint32
	lastPLIRequest    time.Time
	pliRetries        int
	nextPLIRetry      time.Time
	requestKeyframe   func(reason string, timestamp uint32)
	pendingFrameInfo  map[uint32]*bufferedScreenKeyframe
	frame             receivedScreenFrame
	depacketizer      codecs.AV1Depacketizer
	h264Depacketizer  codecs.H264Packet
	h264Fragment      h264FragmentState
	codec             byte
}

// Frame bytes are borrowed until the callback returns. Queued output owns a copy.
type screenFrameReceiver func(frame receivedScreenFrame, dropReason string) bool

func isScreenSequenceStart(packet *rtp.Packet) bool {
	return len(packet.Payload) > 1 && packet.Payload[0]&(av1Continuation|av1NewSequence) == av1NewSequence
}

func isH264SequenceStart(packet *rtp.Packet) bool {
	if len(packet.Payload) == 0 {
		return false
	}
	payload := packet.Payload
	switch payload[0] & h264NALUTypeMask {
	case h264SPSNALUType:
		return payload[0]&0x80 == 0
	case h264FUAType:
		return len(payload) >= 3 && payload[0]&0x80 == 0 && payload[1]&0x20 == 0 &&
			payload[1]&h264FUStart != 0 && payload[1]&h264FUEnd == 0 &&
			payload[1]&h264NALUTypeMask == h264SPSNALUType
	case h264STAPAType:
		if payload[0]&0x80 != 0 {
			return false
		}
		hasSPS := false
		offset := 1
		for offset+2 <= len(payload) {
			length := int(payload[offset])<<8 | int(payload[offset+1])
			offset += 2
			if length == 0 || offset+length > len(payload) {
				return false
			}
			if payload[offset]&0x80 != 0 {
				return false
			}
			hasSPS = hasSPS || payload[offset]&h264NALUTypeMask == h264SPSNALUType
			offset += length
		}
		return hasSPS && offset == len(payload)
	}
	return false
}

func isAssemblerSequenceStart(packet *rtp.Packet, codec byte) bool {
	if codec == videoCodecH264 {
		return isH264SequenceStart(packet)
	}
	return isScreenSequenceStart(packet)
}

func validateH264Payload(state *h264FragmentState, payload []byte) bool {
	if len(payload) == 0 {
		return false
	}
	typ := payload[0] & h264NALUTypeMask
	if typ > 0 && typ < h264STAPAType {
		return payload[0]&0x80 == 0 && !state.open
	}
	if typ == h264STAPAType {
		if payload[0]&0x80 != 0 || state.open {
			return false
		}
		count := 0
		offset := 1
		for offset+2 <= len(payload) {
			length := int(payload[offset])<<8 | int(payload[offset+1])
			offset += 2
			if length == 0 || offset+length > len(payload) {
				return false
			}
			naluType := payload[offset] & h264NALUTypeMask
			if payload[offset]&0x80 != 0 || naluType == 0 || naluType >= h264STAPAType {
				return false
			}
			count++
			offset += length
		}
		return count > 0 && offset == len(payload)
	}
	if typ != h264FUAType || len(payload) < 3 || payload[0]&0x80 != 0 || payload[1]&0x20 != 0 {
		return false
	}
	start := payload[1]&h264FUStart != 0
	end := payload[1]&h264FUEnd != 0
	naluType := payload[1] & h264NALUTypeMask
	if naluType == 0 || naluType >= h264STAPAType || start == state.open || start && end {
		return false
	}
	if !start && (!state.open || state.naluType != naluType) {
		return false
	}
	if !start && state.naluRefIDC != payload[0]&0x60 {
		return false
	}
	if start {
		state.open = true
		state.naluType = naluType
		state.naluRefIDC = payload[0] & 0x60
	}
	if end {
		state.open = false
		state.naluType = 0
		state.naluRefIDC = 0
	}
	return true
}

func h264AnnexBHasKeyframe(data []byte) bool {
	var hasSPS, hasPPS bool
	for offset := 0; offset+4 < len(data); {
		start, prefixLength := -1, 0
		for index := offset; index+2 < len(data); index++ {
			if data[index] != 0 || data[index+1] != 0 {
				continue
			}
			if data[index+2] == 1 {
				start, prefixLength = index, 3
				break
			}
			if index+3 < len(data) && data[index+2] == 0 && data[index+3] == 1 {
				start, prefixLength = index, 4
				break
			}
		}
		if start < 0 || start+prefixLength+1 >= len(data) {
			break
		}
		nalStart := start + prefixLength
		nalType := data[nalStart] & h264NALUTypeMask
		switch {
		case nalType == h264SPSNALUType:
			hasSPS = true
		case nalType == h264PPSNALUType:
			hasPPS = true
		case nalType == h264IDRType && hasSPS && hasPPS:
			return true
		}
		offset = nalStart + 1
	}
	return false
}

func (a *screenFrameAssembler) push(packet *rtp.Packet, now time.Time, receive screenFrameReceiver) {
	if len(packet.Payload) == 0 {
		return
	}

	if a.haveSequence {
		distance := int16(packet.SequenceNumber - a.next)
		if distance < 0 {
			// A retry of a packet we already consumed or discarded.
			return
		}
		if a.synchronized && distance >= directScreenMaxReorder {
			a.dropGap(int(distance), packet.Timestamp, "packetGap", receive)
			a.resetOrdering()
			a.next = packet.SequenceNumber
		}
	}

	input := screenRTPPacket{packet, now}
	if !a.synchronized {
		start := isAssemblerSequenceStart(packet, a.codec)
		if a.retryOnResume {
			// A PLI sent during silence may never have reached the publisher.
			// Advance at most one retry per recovery, preserving the PLI cooldown.
			a.retryOnResume = false
			if retry := a.lastPLIRequest.Add(directScreenLostKeyRetry); !start && retry.Before(a.nextPLIRetry) {
				a.nextPLIRetry = retry
				a.resumeRetryUsed = true
			}
		}
		if !start {
			a.queuePacket(input)
			return
		}
		a.next = packet.SequenceNumber
		a.haveSequence = true
		a.synchronized = true
		for seq := range a.pending {
			if distance := int16(seq - a.next); distance < 0 || distance >= directScreenMaxReorder {
				input := a.pending[seq]
				a.removeFramePacket(input.packet)
				delete(a.pending, seq)
			}
		}
	}
	if packet.SequenceNumber != a.next {
		a.queuePacket(input)
		if keyframe, complete := a.completeBufferedKeyframe(packet.Timestamp); complete {
			start := keyframe.SequenceNumber
			missing := uint16(start - a.next)
			a.dropGap(int(missing), keyframe.Timestamp, "packetGapRecovered", receive)
			a.discardBefore(start)
			a.next = start
			a.gapSince = now
			a.earlyPLIRequested = false
			a.drain(now, receive)
		}
		return
	}

	a.appendPacket(input, now, receive)
	a.drain(now, receive)
}

func (a *screenFrameAssembler) completeBufferedKeyframe(timestamp uint32) (*rtp.Packet, bool) {
	info := a.pendingFrameInfo[timestamp]
	if info == nil || info.checked || !info.hasStart || !info.hasMarker ||
		uint16(info.marker-info.start)+1 != uint16(info.packetCount) {
		return nil, false
	}
	info.checked = true
	input, exists := a.pending[info.start]
	if !exists || !bufferedKeyframeComplete(a.pending, info.start, timestamp, a.codec) {
		return nil, false
	}
	return input.packet, true
}

func bufferedKeyframeComplete(pending map[uint16]screenRTPPacket, start uint16, timestamp uint32, codec byte) bool {
	depacketizer := codecs.AV1Depacketizer{}
	h264Depacketizer := codecs.H264Packet{}
	var dataBytes int
	var payloadBytes int
	var h264FrameData []byte
	var h264Fragment h264FragmentState
	for sequence := start; ; sequence++ {
		input, exists := pending[sequence]
		if !exists || input.packet.Timestamp != timestamp || len(input.packet.Payload) < 2 {
			return false
		}
		payloadBytes += len(input.packet.Payload)
		if payloadBytes > maxFrameBytes {
			return false
		}
		var data []byte
		var err error
		if codec == videoCodecH264 {
			if !validateH264Payload(&h264Fragment, input.packet.Payload) {
				return false
			}
			data, err = h264Depacketizer.Unmarshal(input.packet.Payload)
		} else {
			continuation := input.packet.Payload[0]&av1Continuation != 0
			if depacketizer.Y != continuation {
				return false
			}
			data, err = depacketizer.Unmarshal(input.packet.Payload)
		}
		if err != nil || dataBytes+len(data) > maxFrameBytes-4 {
			return false
		}
		dataBytes += len(data)
		if codec == videoCodecH264 {
			h264FrameData = append(h264FrameData, data...)
		}
		if input.packet.Marker {
			if codec == videoCodecH264 {
				if h264Fragment.open {
					return false
				}
				return h264AnnexBHasKeyframe(h264FrameData)
			}
			return !depacketizer.Y && dataBytes != 0
		}
	}
}

func (a *screenFrameAssembler) discardBefore(start uint16) {
	for sequence := range a.pending {
		if int16(sequence-start) < 0 {
			input := a.pending[sequence]
			a.removeFramePacket(input.packet)
			delete(a.pending, sequence)
		}
	}
}

func (a *screenFrameAssembler) queuePacket(input screenRTPPacket) {
	if len(a.pending) >= directScreenMaxReorder {
		return
	}
	if a.pending == nil {
		a.pending = make(map[uint16]screenRTPPacket)
	}
	if a.pendingFrameInfo == nil {
		a.pendingFrameInfo = make(map[uint32]*bufferedScreenKeyframe)
	}
	seq := input.packet.SequenceNumber
	if _, exists := a.pending[seq]; !exists {
		a.pending[seq] = input
		info := a.pendingFrameInfo[input.packet.Timestamp]
		if info == nil {
			info = &bufferedScreenKeyframe{}
			a.pendingFrameInfo[input.packet.Timestamp] = info
		}
		info.packetCount++
		if isAssemblerSequenceStart(input.packet, a.codec) {
			info.start = seq
			info.hasStart = true
		}
		if input.packet.Marker {
			info.marker = seq
			info.hasMarker = true
		}
	}
	if a.gapSince.IsZero() {
		a.gapSince = input.at
	}
}

func (a *screenFrameAssembler) drain(now time.Time, receive screenFrameReceiver) {
	progressed := false
	for {
		input, exists := a.pending[a.next]
		if !exists {
			break
		}
		delete(a.pending, a.next)
		a.removeFramePacket(input.packet)
		a.appendPacket(input, now, receive)
		progressed = true
	}
	if progressed && len(a.pending) != 0 {
		a.gapSince = now
		a.earlyPLIRequested = false
	}
	if len(a.pending) == 0 {
		a.gapSince = time.Time{}
		a.earlyPLIRequested = false
	}
}

func (a *screenFrameAssembler) removeFramePacket(packet *rtp.Packet) {
	info := a.pendingFrameInfo[packet.Timestamp]
	if info == nil {
		return
	}
	info.packetCount--
	if isAssemblerSequenceStart(packet, a.codec) && info.start == packet.SequenceNumber {
		info.hasStart = false
	}
	if packet.Marker && info.marker == packet.SequenceNumber {
		info.hasMarker = false
	}
	if info.packetCount == 0 {
		delete(a.pendingFrameInfo, packet.Timestamp)
	}
}

func (a *screenFrameAssembler) appendPacket(input screenRTPPacket, now time.Time, receive screenFrameReceiver) {
	a.next++
	packet := input.packet
	if a.frame.packets != 0 && packet.Timestamp != a.frame.timestamp {
		// A frame that changed timestamp without its marker cannot extend the decode chain.
		a.dropFrame("missingMarker", receive)
	}
	frame := &a.frame
	if frame.packets == 0 {
		frame.timestamp = packet.Timestamp
		frame.keyframe = isAssemblerSequenceStart(packet, a.codec)
		frame.first = input.at
		frame.last = input.at
	}
	if input.at.Before(frame.first) {
		frame.first = input.at
	}
	if input.at.After(frame.last) {
		frame.last = input.at
	}
	frame.packets++
	a.progressAt = now

	var data []byte
	var err error
	if a.codec == videoCodecH264 {
		if !validateH264Payload(&a.h264Fragment, packet.Payload) {
			a.dropFrame("invalidFragment", receive)
			return
		}
		data, err = a.h264Depacketizer.Unmarshal(packet.Payload)
	} else {
		continuation := packet.Payload[0]&av1Continuation != 0
		if a.depacketizer.Y != continuation || len(packet.Payload) < 2 {
			a.dropFrame("invalidFragment", receive)
			return
		}
		data, err = a.depacketizer.Unmarshal(packet.Payload)
	}
	frame.payloadBytes += len(packet.Payload)
	if frame.payloadBytes > maxFrameBytes {
		a.dropFrame("frameTooLarge", receive)
		return
	}
	if err != nil || len(frame.data)+len(data) > maxFrameBytes-4 {
		a.dropFrame("invalidPayload", receive)
		return
	}
	frame.data = append(frame.data, data...)
	if !packet.Marker {
		return
	}

	if (a.codec == videoCodecH264 && a.h264Fragment.open) ||
		(a.codec != videoCodecH264 && a.depacketizer.Y) || len(frame.data) == 0 {
		a.dropFrame("invalidMarker", receive)
		return
	}
	if a.codec == videoCodecH264 {
		frame.keyframe = h264AnnexBHasKeyframe(frame.data)
	}
	if a.awaitKeyframe && !frame.keyframe {
		a.dropFrame("waitingForKeyframe", receive)
		return
	}

	a.awaitKeyframe = !receive(*frame, "")
	if !a.awaitKeyframe && a.recoveryActive {
		a.finishRecovery()
	}
	a.clearFrame()
}

func (a *screenFrameAssembler) repairDeadline() time.Time {
	var deadline time.Time
	if !a.gapSince.IsZero() {
		deadline = a.gapSince.Add(directScreenRepairWait)
	} else if a.frame.packets != 0 {
		deadline = a.progressAt.Add(directScreenRepairWait)
	}
	return deadline
}

func (a *screenFrameAssembler) deadline() time.Time {
	deadline := a.repairDeadline()
	if !a.nextPLIRetry.IsZero() && (deadline.IsZero() || a.nextPLIRetry.Before(deadline)) {
		deadline = a.nextPLIRetry
	}
	return deadline
}

func (a *screenFrameAssembler) expire(now time.Time, receive screenFrameReceiver) {
	if !a.nextPLIRetry.IsZero() && !now.Before(a.nextPLIRetry) {
		if a.hasBufferedKeyframeStart() {
			a.nextPLIRetry = now.Add(directScreenRepairWait)
		} else if a.pliRetries >= directScreenPLIMaxRetries {
			a.nextPLIRetry = time.Time{}
		} else {
			a.requestRecovery("recoveryRetry", a.frame.timestamp, now)
		}
	}
	if !a.gapSince.IsZero() && !a.earlyPLIRequested && !now.Before(a.gapSince.Add(directScreenEarlyPLIWait)) {
		if a.severeGapWithoutBufferedKeyframe() {
			a.earlyPLIRequested = true
			a.requestRecovery("packetGap", a.frame.timestamp, now)
		}
	}

	deadline := a.repairDeadline()
	if deadline.IsZero() || now.Before(deadline) {
		return
	}

	if !a.synchronized {
		receive(receivedScreenFrame{}, "waitingForKeyframe")
		a.resetOrdering()
		return
	}

	// A later keyframe may already be queued while waiting for a repair.
	var keyframe, first *rtp.Packet
	for seq, input := range a.pending {
		offset := uint16(seq - a.next)
		if first == nil || offset < uint16(first.SequenceNumber-a.next) {
			first = input.packet
		}
		if isAssemblerSequenceStart(input.packet, a.codec) && (keyframe == nil || offset < uint16(keyframe.SequenceNumber-a.next)) {
			keyframe = input.packet
		}
	}
	if first == nil {
		// No later packets arrived while this frame was waiting for repair.
		a.retryOnResume = !a.resumeRetryUsed
		a.dropFrame("incompleteFrame", receive)
	} else {
		reason := "packetGap"
		if keyframe != nil {
			reason = "packetGapKeyframePending"
		}
		a.dropGap(int(uint16(first.SequenceNumber-a.next)), first.Timestamp, reason, receive)
	}
	if keyframe == nil {
		a.resetOrdering()
		return
	}

	start := keyframe.SequenceNumber
	a.discardBefore(start)
	a.next = start
	a.gapSince = now
	a.drain(now, receive)
}

func (a *screenFrameAssembler) severeGapWithoutBufferedKeyframe() bool {
	if len(a.pending) == 0 {
		return false
	}
	if a.hasBufferedKeyframeStart() {
		return false
	}
	for offset := uint16(0); offset < directScreenSevereGapPackets; offset++ {
		if _, exists := a.pending[a.next+offset]; exists {
			return false
		}
	}
	return true
}

func (a *screenFrameAssembler) hasBufferedKeyframeStart() bool {
	if a.frame.packets != 0 && a.frame.keyframe {
		return true
	}
	for _, info := range a.pendingFrameInfo {
		if info.hasStart {
			return true
		}
	}
	return false
}

func (a *screenFrameAssembler) resetOrdering() {
	clear(a.pending)
	clear(a.pendingFrameInfo)
	a.synchronized = false
	a.gapSince = time.Time{}
	a.earlyPLIRequested = false
}

func (a *screenFrameAssembler) requestRecovery(reason string, timestamp uint32, now time.Time) {
	if a.requestKeyframe == nil {
		return
	}
	if a.recoveryActive && reason != "recoveryRetry" {
		if a.pliRetries < directScreenPLIMaxRetries || now.Sub(a.lastPLIRequest) < directScreenPLIRetryMax {
			return
		}
		a.finishRecovery()
	}
	if !a.recoveryActive {
		a.recoveryTimestamp = timestamp
	} else {
		timestamp = a.recoveryTimestamp
	}
	a.recoveryActive = true
	if reason == "recoveryRetry" {
		a.pliRetries++
	}
	a.requestKeyframe(reason, timestamp)
	a.lastPLIRequest = now
	delay := min(directScreenPLIRetryMax, directScreenPLIRetryBase<<min(a.pliRetries, 3))
	a.nextPLIRetry = now.Add(delay)
}

func (a *screenFrameAssembler) finishRecovery() {
	a.retryOnResume = false
	a.resumeRetryUsed = false
	a.recoveryActive = false
	a.recoveryTimestamp = 0
	a.pliRetries = 0
	a.nextPLIRetry = time.Time{}
}

func (a *screenFrameAssembler) dropGap(packets int, nextTimestamp uint32, reason string, receive screenFrameReceiver) {
	if a.frame.packets == 0 {
		a.frame.timestamp = nextTimestamp
	}
	a.frame.discarded = packets
	a.dropFrame(reason, receive)
}

func (a *screenFrameAssembler) dropFrame(reason string, receive screenFrameReceiver) {
	// Once the first recovery keyframe is lost, retry as soon as the PLI
	// cooldown and a small delivery margin have elapsed.
	if a.frame.keyframe && a.recoveryActive && a.pliRetries == 0 {
		if retry := a.lastPLIRequest.Add(directScreenLostKeyRetry); retry.Before(a.nextPLIRetry) {
			a.nextPLIRetry = retry
		}
	}
	if reason != "waitingForKeyframe" {
		a.frame.discarded += a.frame.packets
	}
	receive(a.frame, reason)
	a.awaitKeyframe = true
	a.clearFrame()
}

func (a *screenFrameAssembler) clearFrame() {
	var scratch []byte
	if a.codec == videoCodecAV1 && cap(a.frame.data) <= maxRetainedAV1FrameBytes {
		scratch = a.frame.data[:0]
	}
	a.frame = receivedScreenFrame{data: scratch}
	a.depacketizer = codecs.AV1Depacketizer{}
	a.h264Depacketizer = codecs.H264Packet{}
	a.h264Fragment = h264FragmentState{}
}

func (b *bridge) readScreen(ctx context.Context, track *webrtc.TrackRemote, slot int) {
	codec := videoCodecAV1
	if strings.EqualFold(track.Codec().MimeType, webrtc.MimeTypeH264) {
		codec = videoCodecH264
	}
	var readDeadline time.Time
	mediaEpoch := b.directMediaEpoch.Load()
	var assembler screenFrameAssembler
	receive := func(frame receivedScreenFrame, dropReason string) bool {
		assembledAt := time.Now()
		if dropReason == "" && !b.enqueueMedia(ctx, packVideoSample(slot, 2, codec, frame.keyframe, frame.data)) {
			dropReason = "bridgeQueueRejected"
		}
		if frame.packets != 0 || frame.discarded != 0 {
			event := screenFrameEvent{
				RTPTime: frame.timestamp, Keyframe: frame.keyframe, Bytes: len(frame.data), Packets: frame.packets,
				Dropped: dropReason != "", DropReason: dropReason, OccurredUs: unixMicro(assembledAt),
				PreviousDrops: frame.discarded,
			}
			if frame.packets != 0 {
				event.FirstPacketUs = unixMicro(frame.first)
				event.LastPacketUs = unixMicro(frame.last)
				event.AssemblyUs = assembledAt.Sub(frame.first).Microseconds()
				event.PacketSpanUs = frame.last.Sub(frame.first).Microseconds()
			}
			b.recordScreenFrame(event)
		}
		if dropReason != "" && dropReason != "packetGapRecovered" &&
			dropReason != "packetGapKeyframePending" && b.directMediaEpoch.Load()&1 == 0 {
			assembler.requestRecovery(dropReason, frame.timestamp, assembledAt)
		}
		return dropReason == ""
	}
	requestKeyframe := func(reason string, timestamp uint32) {
		if b.directMediaEpoch.Load()&1 == 0 {
			b.requestVideoPLI(ctx, slot, 2, codec, track.SSRC(), reason, timestamp)
		}
	}
	assembler = screenFrameAssembler{requestKeyframe: requestKeyframe, codec: codec}
	for ctx.Err() == nil {
		epoch := b.directMediaEpoch.Load()
		if epoch != mediaEpoch {
			assembler = screenFrameAssembler{requestKeyframe: requestKeyframe, codec: codec}
			mediaEpoch = epoch
		}

		now := time.Now()
		assembler.expire(now, receive)
		deadline := assembler.deadline()
		// A Pion read blocked on primary RTP only checks its RTX queue on the next read.
		if poll := now.Add(directScreenRepairPoll); !deadline.IsZero() && poll.Before(deadline) {
			deadline = poll
		}
		// Keep an earlier active deadline to avoid resetting the RTP read timer for every packet.
		if deadline != readDeadline && (deadline.IsZero() || !readDeadline.After(now) || deadline.Before(readDeadline)) {
			if err := track.SetReadDeadline(deadline); err != nil {
				log.Printf("set screen RTP read deadline publisher=%d: %v", slot, err)
				return
			}
			readDeadline = deadline
		}

		packet, _, err := track.ReadRTP()
		arrivedAt := time.Now()
		if err != nil {
			var timeout net.Error
			if !readDeadline.IsZero() && errors.As(err, &timeout) && timeout.Timeout() {
				continue
			}
			if ctx.Err() == nil {
				log.Printf("remote RTP ended publisher=%d source=screen: %v", slot, err)
			}
			return
		}
		if epoch = b.directMediaEpoch.Load(); epoch != mediaEpoch {
			assembler = screenFrameAssembler{requestKeyframe: requestKeyframe, codec: codec}
			mediaEpoch = epoch
		}
		if epoch&1 == 0 {
			assembler.push(packet, arrivedAt, receive)
		}
	}
}
