package main

import (
	"context"
	"crypto/rand"
	"encoding/binary"
	"fmt"
	"log"
	"sync"
	"time"

	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
)

const (
	screenQueueFrames = 6
	screenQueueBytes  = 8 << 20
	screenQueueAge    = 150 * time.Millisecond
	screenPacerTick   = time.Millisecond
	screenBurstMTUs   = 3
)

// screenFrame carries an encoded screen frame until it is sent or discarded.
type screenFrame struct {
	data        []byte
	codec       byte
	keyframe    bool
	admissionID uint32
	targetKbps  uint32
	fps         int
	encodeUs    int64
	queued      time.Time
	timestamp   uint32
	captureTime uint32
}

func (f screenFrame) trace(b *bridge, queueAge time.Duration, firstPacketAt, lastPacketAt time.Time,
	packets int, dropped bool,
	dropReason string) {
	packetSpan := time.Duration(0)
	if !firstPacketAt.IsZero() && !lastPacketAt.IsZero() {
		packetSpan = lastPacketAt.Sub(firstPacketAt)
	}
	b.recordScreenFrame(screenFrameEvent{
		Outbound: true, RTPTime: f.timestamp, CaptureRTPTime: f.captureTime, Keyframe: f.keyframe, Bytes: len(f.data),
		OccurredUs: f.queued.UnixMicro(), EncodeUs: f.encodeUs, QueueUs: queueAge.Microseconds(),
		FirstPacketUs: unixMicro(firstPacketAt), LastPacketUs: unixMicro(lastPacketAt),
		PacketSpanUs: packetSpan.Microseconds(), Packets: packets, Dropped: dropped, DropReason: dropReason,
	})
}

func unixMicro(at time.Time) int64 {
	if at.IsZero() {
		return 0
	}
	return at.UTC().UnixMicro()
}

// ackScreenFrame releases encoder credit when the bridge dequeues or drops a frame.
func (b *bridge) ackScreenFrame(id uint32) {
	if id == 0 {
		return
	}
	data := make([]byte, 4)
	binary.BigEndian.PutUint32(data, id)
	frame := outputFrame{kind: frameScreenFrameDequeued, data: data}
	select {
	case b.controls <- frame:
		return
	default:
	}
	// Never block while holding the pacer lock. A live session must deliver every credit.
	ctx := b.ctx
	if ctx == nil {
		ctx = context.Background()
	}
	b.startWorker(func() {
		select {
		case b.controls <- frame:
		case <-ctx.Done():
		}
	})
}

// screenPacer serializes the screen RTP track independently from audio and controls.
type screenPacer struct {
	mu              sync.Mutex
	queue           []screenFrame
	queuedBytes     int
	wake            chan struct{}
	queueReset      chan struct{}
	sendAborted     chan struct{}
	demand          bool
	publishing      bool
	needsKeyframe   bool
	lastQueued      time.Time
	lastCapture     uint32
	hasCapture      bool
	timestamp       uint32
	sequence        [3]uint16
	lastKeyframeAsk time.Time
	nextSend        time.Time
}

func (b *bridge) initializeScreenRTP() error {
	if b.screenTrack == nil {
		return nil
	}
	var seed [8]byte
	if _, err := rand.Read(seed[:]); err != nil {
		return err
	}
	b.screenPacer = &screenPacer{
		queue: make([]screenFrame, 0, screenQueueFrames), wake: make(chan struct{}, 1),
		queueReset: make(chan struct{}), sendAborted: make(chan struct{}),
		demand: !b.direct, needsKeyframe: true,
		sequence:  [3]uint16{binary.BigEndian.Uint16(seed[:2]), binary.BigEndian.Uint16(seed[:2]) + 1},
		timestamp: binary.BigEndian.Uint32(seed[4:]),
	}
	return nil
}

func (b *bridge) startScreenPacer(ctx context.Context) {
	if b.screenPacer != nil {
		b.startWorker(func() { b.screenPacer.run(ctx, b) })
	}
}

func (b *bridge) queueScreenFrame(frame screenFrame) {
	p := b.screenPacer
	p.mu.Lock()
	if !p.publishing || !p.demand {
		p.mu.Unlock()
		b.ackScreenFrame(frame.admissionID)
		return
	}
	frame.queued = time.Now()
	if !p.lastQueued.IsZero() {
		// Keep capture cadence independent of encoder and bridge scheduling jitter.
		ticks := int32(frame.captureTime - p.lastCapture)
		if p.hasCapture && ticks > 0 {
			p.timestamp += uint32(ticks)
		} else {
			elapsed := frame.queued.Sub(p.lastQueued).Microseconds()
			p.timestamp += uint32(max(elapsed*9/100, 1))
		}
	}
	p.lastCapture = frame.captureTime
	p.hasCapture = true
	p.lastQueued = frame.queued
	frame.timestamp = p.timestamp

	// The worker can finish the current frame. A later keyframe starts a new
	// reference chain after the dropped frames.
	if len(p.queue) == screenQueueFrames || p.queuedBytes+len(frame.data) > screenQueueBytes {
		p.dropQueueLocked(b, "queueOverflow")
	}
	if len(frame.data) > screenQueueBytes {
		p.requestKeyframeLocked(b, "pacerOversizedFrame")
		p.mu.Unlock()
		b.ackScreenFrame(frame.admissionID)
		frame.trace(b, 0, time.Time{}, time.Time{}, 0, true, "oversizedFrame")
		return
	}
	if p.needsKeyframe && !frame.keyframe {
		p.requestKeyframeLocked(b, "pacerWaitingForKeyframe")
		p.mu.Unlock()
		b.ackScreenFrame(frame.admissionID)
		frame.trace(b, 0, time.Time{}, time.Time{}, 0, true, "waitingForKeyframe")
		return
	}
	p.needsKeyframe = false
	p.queuedBytes += len(frame.data)
	p.queue = append(p.queue, frame)
	select {
	case p.wake <- struct{}{}:
	default:
	}
	p.mu.Unlock()
}

func (p *screenPacer) dropQueueLocked(b *bridge, reason string) {
	for _, frame := range p.queue {
		b.ackScreenFrame(frame.admissionID)
		frame.trace(b, time.Since(frame.queued), time.Time{}, time.Time{}, 0, true, reason)
	}
	clear(p.queue)
	p.queue = p.queue[:0]
	p.queuedBytes = 0
	p.needsKeyframe = true
}

func (p *screenPacer) resetQueueLocked(b *bridge, reason string) {
	close(p.queueReset)
	p.queueReset = make(chan struct{})
	p.dropQueueLocked(b, reason)
}

func (p *screenPacer) resetLocked(b *bridge, reason string) {
	close(p.sendAborted)
	p.sendAborted = make(chan struct{})
	p.nextSend = time.Time{}
	p.resetQueueLocked(b, reason)
}

func (b *bridge) resetScreenPacer() {
	select {
	case <-b.ready:
	default:
		return
	}
	if p := b.screenPacer; p != nil {
		p.mu.Lock()
		p.resetLocked(b, "transportReset")
		p.mu.Unlock()
	}
}

func (b *bridge) setScreenDemand(enabled bool) {
	if p := b.screenPacer; p != nil {
		p.mu.Lock()
		if p.demand != enabled {
			p.demand = enabled
			p.resetQueueLocked(b, "demandChanged")
		}
		p.mu.Unlock()
	}
}

func (b *bridge) setScreenPublishing(enabled bool) {
	if p := b.screenPacer; p != nil {
		p.mu.Lock()
		if p.publishing != enabled {
			p.publishing = enabled
			p.hasCapture = false
			p.resetLocked(b, "publishingChanged")
		}
		p.mu.Unlock()
	}
}

func (b *bridge) setScreenCodec(codec byte) {
	if codec != videoCodecH264 {
		codec = videoCodecAV1
	}
	b.activeScreenCodec.Store(uint32(codec))
	if p := b.screenPacer; p != nil {
		p.mu.Lock()
		p.hasCapture = false
		p.resetLocked(b, "codecChanged")
		p.mu.Unlock()
	}
}

func managedScreenKeyframe(reason string) outputFrame {
	return outputFrame{kind: frameVideoKeyframe, data: append([]byte{2}, reason...)}
}

func (p *screenPacer) requestKeyframeLocked(b *bridge, reason string) {
	if !b.transportReadyForMedia() {
		return
	}
	now := time.Now()
	if now.Sub(p.lastKeyframeAsk) < 350*time.Millisecond {
		return
	}
	select {
	case b.controls <- managedScreenKeyframe(reason):
		p.lastKeyframeAsk = now
	default:
		log.Printf("drop screen keyframe request because control queue is full reason=%s", reason)
	}
}

func (p *screenPacer) pop(b *bridge) (screenFrame, <-chan struct{}, <-chan struct{}) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if len(p.queue) == 0 {
		return screenFrame{}, nil, nil
	}
	frame := p.queue[0]
	copy(p.queue, p.queue[1:])
	p.queue[len(p.queue)-1] = screenFrame{}
	p.queue = p.queue[:len(p.queue)-1]
	p.queuedBytes -= len(frame.data)
	b.ackScreenFrame(frame.admissionID)
	return frame, p.queueReset, p.sendAborted
}

func (p *screenPacer) loseFrame(b *bridge, invalidated <-chan struct{}, askForKeyframe bool, reason string) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	select {
	case <-invalidated:
		return false
	default:
	}
	p.resetLocked(b, "recoveryReset")
	if askForKeyframe {
		p.requestKeyframeLocked(b, reason)
	}
	return true
}

func (p *screenPacer) run(ctx context.Context, b *bridge) {
	var previousSendCompleted time.Time
	for ctx.Err() == nil {
		frame, queueReset, sendAborted := p.pop(b)
		if queueReset == nil {
			select {
			case <-ctx.Done():
				return
			case <-p.wake:
			}
			continue
		}
		eligibleAt := frame.queued
		if frame.admissionID != 0 {
			// Managed dequeue credit bounds the backlog to a single frame. Count
			// its expiry from when the worker can start it, including after a long IDR.
			eligibleAt = later(eligibleAt, previousSendCompleted)
		}
		deadline := eligibleAt.Add(screenQueueAge)
		if time.Now().After(deadline) {
			frame.trace(b, time.Since(frame.queued), time.Time{}, time.Time{}, 0, true, "queueExpired")
			p.loseFrame(b, queueReset, true, "pacerQueueExpired")
			continue
		}
		if err := p.send(ctx, b, frame, queueReset, sendAborted, deadline); err != nil {
			select {
			case b.failed <- err:
			default:
			}
			return
		}
		previousSendCompleted = time.Now()
	}
}

func (p *screenPacer) send(ctx context.Context, b *bridge, frame screenFrame, queueReset, sendAborted <-chan struct{},
	deadline time.Time) error {
	var queueAge time.Duration
	var firstWrite, lastWrite time.Time
	sent, packetCount := 0, 0
	dropReason := ""
	defer func() {
		if !firstWrite.IsZero() {
			queueAge = firstWrite.Sub(frame.queued)
		} else {
			queueAge = time.Since(frame.queued)
		}
		frame.trace(b, queueAge, firstWrite, lastWrite, sent,
			sent != packetCount || dropReason != "", dropReason)
	}()
	if !b.transportReadyForMedia() {
		dropReason = "transportUnavailable"
		p.loseFrame(b, queueReset, true, "transportUnavailable")
		return nil
	}
	var packets [][]byte
	if frame.codec == videoCodecH264 {
		packets = (&codecs.H264Payloader{}).Payload(videoMTU, frame.data)
	} else {
		packets = (&codecs.AV1Payloader{}).Payload(videoMTU, frame.data)
	}
	if len(packets) == 0 {
		dropReason = "invalidPayload"
		p.loseFrame(b, queueReset, true, "invalidPayload")
		return nil
	}
	packetCount = len(packets)
	var bytes uint64
	for _, payload := range packets {
		bytes += uint64(len(payload) + 12)
	}
	// Keep normal pacing above the media target so ordinary frame-size variation
	// can drain promptly. Reduce the peak while the transport estimator reports congestion.
	targetBps := uint64(max(frame.targetKbps, 64)) * 1000
	peakBps := targetBps * 5 / 2
	if b.senderBandwidth != nil && b.senderBandwidth.congested.Load() {
		peakBps = targetBps
	}
	frameBps := bytes * 8 * uint64(max(frame.fps, 1))
	rate := min(peakBps, max(targetBps, frameBps))
	burst := time.Duration(uint64(screenBurstMTUs*videoMTU*8) * uint64(time.Second) / rate)
	coalesceWindow := min(screenPacerTick, burst/2)
	burst -= coalesceWindow

	var timer *time.Timer
	defer func() {
		if timer != nil {
			timer.Stop()
		}
	}()
	due := time.Now()
	p.mu.Lock()
	if !p.nextSend.IsZero() {
		due = later(p.nextSend, due)
	}
	p.mu.Unlock()
	invalidated := queueReset
	for index, payload := range packets {
		// Group less than one millisecond of bytes instead of arming a timer for
		// every datagram at higher bitrates.
		if wait := time.Until(due); wait >= coalesceWindow {
			if timer == nil {
				timer = time.NewTimer(wait)
			} else {
				timer.Reset(wait)
			}
			select {
			case <-timer.C:
			case <-invalidated:
				dropReason = "pacerGenerationChanged"
				return nil
			case <-ctx.Done():
				dropReason = "cancelled"
				return nil
			}
		}
		if !b.transportReadyForMedia() {
			dropReason = "transportUnavailable"
			p.loseFrame(b, invalidated, true, "transportUnavailable")
			return nil
		}
		if sent == 0 && time.Now().After(deadline) {
			dropReason = "queueExpired"
			p.loseFrame(b, queueReset, true, "pacerQueueExpired")
			return nil
		}
		codecIndex := 0
		if frame.codec == videoCodecH264 {
			codecIndex = 1
		}
		screenTrack := b.screenTrack
		if frame.codec == videoCodecH264 {
			screenTrack = b.screenH264Track
		}
		if screenTrack == nil {
			dropReason = "codecTrackUnavailable"
			p.loseFrame(b, invalidated, true, dropReason)
			return nil
		}
		select {
		case <-invalidated:
			dropReason = "pacerGenerationChanged"
			return nil
		case <-ctx.Done():
			dropReason = "cancelled"
			return nil
		default:
		}
		packet := &rtp.Packet{Header: rtp.Header{Version: 2, SequenceNumber: p.sequence[codecIndex],
			Timestamp: frame.timestamp, Marker: index == len(packets)-1}, Payload: payload}
		p.sequence[codecIndex]++
		now := time.Now()
		if err := screenTrack.WriteRTP(packet); err != nil {
			ready := b.transportReadyForMedia()
			if !ready {
				dropReason = "transportUnavailable"
			} else if ctx.Err() == nil {
				dropReason = "writeFailed"
			} else {
				dropReason = "cancelled"
			}
			if ctx.Err() == nil && p.loseFrame(b, sendAborted, !ready, "pacerPartialSend") && ready {
				return fmt.Errorf("write screen RTP packet: %w", err)
			}
			return nil
		}
		if sent == 0 {
			firstWrite = now
			// A demand change can discard unstarted frames. Once a packet is sent,
			// finish at the marker unless the publication or transport stops it.
			invalidated = sendAborted
		}
		lastWrite = now
		sent++
		packetBits := uint64(len(payload)+12) * 8
		// Bound late-wakeup credit before charging the packet just sent.
		due = later(due, now.Add(-burst)).Add(time.Duration(packetBits * uint64(time.Second) / rate))
	}
	p.mu.Lock()
	if p.sendAborted == sendAborted {
		p.nextSend = due
	}
	p.mu.Unlock()
	return nil
}

func later(first, second time.Time) time.Time {
	if first.After(second) {
		return first
	}
	return second
}
