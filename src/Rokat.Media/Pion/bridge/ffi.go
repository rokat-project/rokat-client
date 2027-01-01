package main

/*
#include <stdint.h>
*/
import "C"

import (
	"sync"
	"sync/atomic"
	"time"
	"unsafe"
)

const (
	ffiInputQueueSize        = 16
	ffiAudioQueueSize        = 4
	ffiICECandidateQueueSize = 128
)

type ffiSession struct {
	stop          chan struct{}
	finished      chan struct{}
	inputs        chan inputFrame
	audioInputs   chan inputFrame
	iceCandidates chan inputFrame
	events        chan outputFrame
	stopOnce      sync.Once
	sendMu        sync.Mutex
	direct        bool // protected by sendMu
	receiveMu     sync.Mutex
	receiveTimer  *time.Timer
	pending       outputFrame
	hasPending    bool
}

func (s *ffiSession) copyPending(kind *byte, buffer []byte) int {
	if !s.hasPending {
		return -1
	}
	frame := s.pending
	required := len(frame.data) + 1
	if len(frame.data) > len(buffer) {
		return required
	}
	*kind = frame.kind
	copy(buffer, frame.data)
	s.pending = outputFrame{}
	s.hasPending = false
	return required
}

var (
	ffiSessionsMu sync.RWMutex
	ffiSessions   = make(map[int64]*ffiSession)
	ffiNextHandle atomic.Int64
)

func newFFISession() *ffiSession {
	session := &ffiSession{
		stop:          make(chan struct{}),
		finished:      make(chan struct{}),
		inputs:        make(chan inputFrame, ffiInputQueueSize),
		audioInputs:   make(chan inputFrame, ffiAudioQueueSize),
		iceCandidates: make(chan inputFrame, ffiICECandidateQueueSize),
		events:        make(chan outputFrame, 1),
	}
	go func() {
		defer close(session.finished)
		defer session.stopSession()
		runSession(session.inputs, session.audioInputs, session.iceCandidates, session.events, session.stop)
	}()
	return session
}

func (s *ffiSession) stopSession() {
	s.sendMu.Lock()
	defer s.sendMu.Unlock()
	s.stopOnce.Do(func() {
		close(s.stop)
	})
}

//export pion_client_create
func pion_client_create() C.int64_t {
	handle := ffiNextHandle.Add(1)
	if handle <= 0 {
		return -1
	}
	session := newFFISession()
	ffiSessionsMu.Lock()
	ffiSessions[handle] = session
	ffiSessionsMu.Unlock()
	return C.int64_t(handle)
}

//export pion_client_send
func pion_client_send(handle C.int64_t, kind C.uint8_t, prefix *C.uint8_t, prefixLength C.int32_t, payload *C.uint8_t, payloadLength C.int32_t) C.int32_t {
	if handle <= 0 || prefixLength < 0 || payloadLength < 0 || int64(prefixLength)+int64(payloadLength)+1 > maxFrameBytes ||
		(prefixLength > 0 && prefix == nil) || (payloadLength > 0 && payload == nil) {
		return -2
	}
	session := lookupFFISession(int64(handle))
	if session == nil {
		return -1
	}
	if !session.sendMu.TryLock() {
		return 1
	}
	defer session.sendMu.Unlock()
	queue := session.inputs
	if kind == C.uint8_t(frameDirectCandidateInput) {
		queue = session.iceCandidates
	}
	if kind == C.uint8_t(frameConnectDirect) {
		session.direct = true
	}
	audio := !session.direct && (kind == C.uint8_t(frameMicrophone) || kind == C.uint8_t(frameScreenAudio))
	if audio {
		queue = session.audioInputs
		// Audio is time sensitive. Discard an old packet instead of blocking control or capture.
		if len(queue) == cap(queue) {
			select {
			case <-queue:
			default:
			}
		}
	}
	select {
	case <-session.stop:
		return -1
	default:
	}
	if len(queue) == cap(queue) {
		return 1
	}
	frame := make([]byte, int(prefixLength)+int(payloadLength))
	if prefixLength > 0 {
		copy(frame, unsafe.Slice((*byte)(unsafe.Pointer(prefix)), int(prefixLength)))
	}
	if payloadLength > 0 {
		copy(frame[int(prefixLength):], unsafe.Slice((*byte)(unsafe.Pointer(payload)), int(payloadLength)))
	}
	select {
	case queue <- inputFrame{kind: byte(kind), payload: frame, queuedAt: time.Now()}:
		return 0
	case <-session.stop:
		return -1
	default:
		return 1
	}
}

//export pion_client_receive
func pion_client_receive(handle C.int64_t, kind *C.uint8_t, buffer *C.uint8_t, capacity C.int32_t, timeoutMs C.int32_t) C.int32_t {
	if handle <= 0 || kind == nil || capacity < 0 || capacity > maxFrameBytes-1 || timeoutMs < 0 || (capacity > 0 && buffer == nil) {
		return -2
	}
	session := lookupFFISession(int64(handle))
	if session == nil {
		return -1
	}
	session.receiveMu.Lock()
	defer session.receiveMu.Unlock()
	select {
	case <-session.stop:
		return -1
	default:
	}
	if !session.hasPending {
		if status := session.waitForOutput(time.Duration(timeoutMs) * time.Millisecond); status <= 0 {
			return C.int32_t(status)
		}
	}
	var destination []byte
	if capacity > 0 {
		destination = unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(capacity))
	}
	return C.int32_t(session.copyPending((*byte)(unsafe.Pointer(kind)), destination))
}

// waitForOutput runs under receiveMu and retains a frame for a possible larger-buffer retry.
func (s *ffiSession) waitForOutput(timeout time.Duration) int {
	var frame outputFrame
	var open bool
	select {
	case frame, open = <-s.events:
	case <-s.stop:
		return -1
	default:
		if timeout == 0 {
			return 0
		}
		if s.receiveTimer == nil {
			s.receiveTimer = time.NewTimer(timeout)
		} else {
			s.receiveTimer.Reset(timeout)
		}
		select {
		case frame, open = <-s.events:
		case <-s.stop:
		case <-s.receiveTimer.C:
			return 0
		}
		s.receiveTimer.Stop()
	}
	if !open {
		return -1
	}
	s.pending = frame
	s.hasPending = true
	return 1
}

//export pion_client_close
func pion_client_close(handle C.int64_t) C.int32_t {
	ffiSessionsMu.RLock()
	session := ffiSessions[int64(handle)]
	ffiSessionsMu.RUnlock()
	if session == nil {
		return 0
	}
	session.stopSession()
	<-session.finished
	ffiSessionsMu.Lock()
	if ffiSessions[int64(handle)] == session {
		delete(ffiSessions, int64(handle))
	}
	ffiSessionsMu.Unlock()
	return 0
}

func lookupFFISession(handle int64) *ffiSession {
	ffiSessionsMu.RLock()
	session := ffiSessions[handle]
	ffiSessionsMu.RUnlock()
	return session
}
