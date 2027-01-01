package main

import (
	"sync"
	"time"
)

const maxScreenTraceEvents = 192

// screenFrameEvent describes one complete encoded screen frame at a bridge boundary.
type screenFrameEvent struct {
	Serial         uint64 `json:"serial"`
	Outbound       bool   `json:"outbound"`
	RTPTime        uint32 `json:"rtpTime"`
	CaptureRTPTime uint32 `json:"captureRtpTime,omitempty"`
	Keyframe       bool   `json:"keyframe"`
	Bytes          int    `json:"bytes"`
	OccurredUs     int64  `json:"occurredUs"`
	FirstPacketUs  int64  `json:"firstPacketUs,omitempty"`
	LastPacketUs   int64  `json:"lastPacketUs,omitempty"`
	EncodeUs       int64  `json:"encodeUs"`
	QueueUs        int64  `json:"queueUs"`
	PacketSpanUs   int64  `json:"packetSpanUs"`
	Packets        int    `json:"packets"`
	Dropped        bool   `json:"dropped"`
	DropReason     string `json:"dropReason,omitempty"`
	AssemblyUs     int64  `json:"assemblyUs,omitempty"`
	PreviousDrops  int    `json:"previousDrops,omitempty"`
}

// screenTrace retains a short, bounded queue of recent screen frames for periodic diagnostics.
type screenTrace struct {
	mu     sync.Mutex
	next   uint64
	head   int
	count  int
	events [maxScreenTraceEvents]screenFrameEvent
}

func (b *bridge) recordScreenFrame(event screenFrameEvent) {
	if !b.direct {
		return
	}
	if event.OccurredUs == 0 {
		event.OccurredUs = time.Now().UTC().UnixMicro()
	}

	trace := &b.screenTrace
	trace.mu.Lock()
	trace.next++
	event.Serial = trace.next
	if trace.count == len(trace.events) {
		trace.events[trace.head] = event
		trace.head = (trace.head + 1) % len(trace.events)
	} else {
		index := (trace.head + trace.count) % len(trace.events)
		trace.events[index] = event
		trace.count++
	}
	trace.mu.Unlock()
}

// takeScreenFrames returns events accumulated since the previous statistics sample.
func (b *bridge) takeScreenFrames() []screenFrameEvent {
	if !b.direct {
		return nil
	}
	trace := &b.screenTrace
	trace.mu.Lock()
	if trace.count == 0 {
		trace.mu.Unlock()
		return nil
	}
	events := make([]screenFrameEvent, trace.count)
	for index := range events {
		events[index] = trace.events[(trace.head+index)%len(trace.events)]
	}
	trace.head = 0
	trace.count = 0
	trace.mu.Unlock()
	return events
}
