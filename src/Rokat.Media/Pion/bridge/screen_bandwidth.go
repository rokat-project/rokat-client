package main

import (
	"math"
	"sync"
	"sync/atomic"
	"time"

	"github.com/pion/interceptor"
	"github.com/pion/webrtc/v4"
	"github.com/pion/webrtc/v4/pkg/media"
	"rokat.local/pion-desktop-bridge/internal/transportfeedback"
)

const (
	screenFeedbackLifetime  = 6 * time.Second
	maximumScreenKbps       = 25_000
	minimumScreenKbps       = 300
	screenAudioReserveKbps  = 192
	maximumAudioReserveKbps = 512
	audioBudgetWindow       = 2 * time.Second
	audioBudgetWarmup       = 250 * time.Millisecond
	audioBudgetSamples      = 128
	audioBudgetHeadroom     = 1.25
)

type audioBudgetSample struct {
	at    time.Time
	bytes uint64
}

type audioBudgetTracker struct {
	mu      sync.Mutex
	samples [2][audioBudgetSamples]audioBudgetSample
	next    [2]int
	count   [2]int
}

// screenBandwidth collects delivery measurements for the managed screen controller.
type screenBandwidth struct {
	wire      *transportfeedback.Transport
	epoch     atomic.Uint32
	congested atomic.Bool
	controlMu sync.Mutex
	audio     audioBudgetTracker
	direct    bool
}

func (s *screenBandwidth) register(engine *webrtc.MediaEngine, registry *interceptor.Registry) error {
	s.wire = transportfeedback.New((maximumScreenKbps + s.audioReserveLimitKbps()) * 1000)
	return s.wire.Register(engine, registry)
}

func (s *screenBandwidth) recordAudioSample(source int, sample media.Sample, now time.Time) {
	if source < 0 || source >= len(s.audio.samples) || len(sample.Data) == 0 ||
		sample.Duration <= 0 || sample.Duration > audioBudgetWindow || len(sample.Data) > maxFrameBytes {
		return
	}
	tracker := &s.audio
	tracker.mu.Lock()
	defer tracker.mu.Unlock()
	index := tracker.next[source]
	tracker.samples[source][index] = audioBudgetSample{at: now, bytes: uint64(len(sample.Data))}
	tracker.next[source] = (index + 1) % audioBudgetSamples
	if tracker.count[source] < audioBudgetSamples {
		tracker.count[source]++
	}
}

func (s *screenBandwidth) audioBudget(now time.Time) (rateKbps, reserveKbps int) {
	tracker := &s.audio
	tracker.mu.Lock()
	defer tracker.mu.Unlock()
	for source := range tracker.samples {
		var bytes uint64
		var oldest time.Time
		for _, sample := range tracker.samples[source][:tracker.count[source]] {
			age := now.Sub(sample.at)
			if sample.at.IsZero() || age < 0 || age >= audioBudgetWindow {
				continue
			}
			bytes += sample.bytes
			if oldest.IsZero() || sample.at.Before(oldest) {
				oldest = sample.at
			}
		}
		if bytes > 0 {
			elapsed := now.Sub(oldest)
			window := min(audioBudgetWindow, max(audioBudgetWarmup, elapsed))
			// Measure recent Opus payload bytes separately for each source.
			windowNanoseconds := uint64(window)
			rateKbps += int((bytes*8*uint64(time.Second) + windowNanoseconds*1000 - 1) /
				(windowNanoseconds * 1000))
		}
	}
	reserveKbps = min(maximumAudioReserveKbps, int(math.Ceil(float64(rateKbps)*audioBudgetHeadroom)))
	return rateKbps, reserveKbps
}

func (s *screenBandwidth) audioReserveLimitKbps() int {
	if s.direct {
		return maximumAudioReserveKbps
	}
	return screenAudioReserveKbps
}

func (s *screenBandwidth) reset() {
	s.controlMu.Lock()
	defer s.controlMu.Unlock()
	s.epoch.Add(1)
	s.congested.Store(false)
	s.wire.Reset()
}
func (s *screenBandwidth) configure(epoch uint32, capacity, extra, id int, congested bool) {
	s.controlMu.Lock()
	defer s.controlMu.Unlock()
	if s.epoch.Load() == epoch {
		s.wire.Configure(capacity, extra, id)
		s.congested.Store(congested)
	}
}
func (s *screenBandwidth) report(now time.Time, out *transportStatistics) {
	s.controlMu.Lock()
	defer s.controlMu.Unlock()
	out.NetworkEpoch = s.epoch.Load()
	out.NetworkSamples = s.wire.Drain()
	reserve := screenAudioReserveKbps
	rate := 0
	if s.direct {
		rate, reserve = s.audioBudget(now)
	}
	d := &screenBandwidthDiagnostics{AudioRateKbps: &rate, AudioReserveKbps: &reserve}
	if last := s.wire.LastFeedback(); !last.IsZero() {
		ms := max(0, now.Sub(last).Seconds()*1000)
		d.FeedbackAgeMs = &ms
	}
	out.ScreenBandwidth = d
}
