package main

import (
	"crypto/rand"
	"encoding/binary"
	"errors"
	"fmt"

	"github.com/pion/rtp"
	"github.com/pion/rtp/codecs"
)

type cameraLayerRecord struct {
	data  []byte
	flags byte
}

type cameraTemporalUnit struct {
	active      bool
	width       int
	height      int
	fps         int
	temporal    byte
	nextSpatial byte
	layers      [3]cameraLayerRecord
}

const cameraMarkingWindow = 2048

// cameraFrameMarking retains the keyframe marker for one camera RTP timestamp.
type cameraFrameMarking struct {
	timestamp uint32
	valid     bool
}

// cameraFrameMarkings holds keyframe markers while SampleBuilder finishes a temporal unit.
type cameraFrameMarkings []cameraFrameMarking

// cameraSampleRecovery prevents dependent camera frames from reaching a decoder after loss.
type cameraSampleRecovery struct {
	awaitKeyframe bool
}

func (m cameraFrameMarkings) record(packet *rtp.Packet, extensionID uint8) {
	if packet == nil || extensionID == 0 || len(m) == 0 {
		return
	}
	value := packet.Header.GetExtension(extensionID)
	if len(value) < 2 || value[0]&0x07 != 0 || value[1]&0x07 != 0 || value[0]&0xa0 != 0xa0 {
		return
	}
	marking := &m[int(packet.Timestamp%uint32(len(m)))]
	*marking = cameraFrameMarking{timestamp: packet.Timestamp, valid: true}
}

func (m cameraFrameMarkings) consume(timestamp uint32) bool {
	if len(m) == 0 {
		return false
	}
	marking := &m[int(timestamp%uint32(len(m)))]
	if !marking.valid || marking.timestamp != timestamp {
		return false
	}
	marking.valid = false
	return true
}

func (r *cameraSampleRecovery) shouldForward(sampleHasData, keyframe bool, droppedPackets uint16) (bool, bool) {
	if !sampleHasData {
		r.awaitKeyframe = true
		return false, true
	}
	if droppedPackets > 0 {
		r.awaitKeyframe = true
	}
	if r.awaitKeyframe && !keyframe {
		return false, true
	}
	if keyframe {
		r.awaitKeyframe = false
	}
	return true, false
}

func (r *cameraSampleRecovery) markDropped() {
	r.awaitKeyframe = true
}

// initializeCameraRTP assigns independent random RTP sequence and timestamp origins to the camera track.
func (b *bridge) initializeCameraRTP() error {
	if b.cameraTrack == nil {
		return nil
	}
	var seed [6]byte
	if _, err := rand.Read(seed[:]); err != nil {
		return err
	}
	b.cameraSeq = binary.BigEndian.Uint16(seed[:2])
	b.cameraTimestamp = binary.BigEndian.Uint32(seed[2:])
	b.cameraNeedsKeyframe.Store(true)
	return nil
}

// accumulateCameraLayer validates and buffers one ordered spatial OBU until its full temporal unit arrives.
func (b *bridge) accumulateCameraLayer(width, height, fps int, spatial, temporal, flags byte, obu []byte) error {
	unit := &b.cameraUnit
	if spatial == 0 {
		if unit.active {
			b.discardCameraTemporalUnit()
			b.cameraNeedsKeyframe.Store(true)
		}
		*unit = cameraTemporalUnit{active: true, width: width, height: height, fps: fps, temporal: temporal}
	} else if !unit.active || spatial != unit.nextSpatial {
		b.discardCameraTemporalUnit()
		b.cameraNeedsKeyframe.Store(true)
		return errors.New("camera spatial layers arrived out of order")
	}
	if unit.width != width || unit.height != height || unit.fps != fps || unit.temporal != temporal || spatial != unit.nextSpatial {
		b.discardCameraTemporalUnit()
		b.cameraNeedsKeyframe.Store(true)
		return errors.New("camera spatial layers do not belong to the same temporal unit")
	}
	unit.layers[spatial] = cameraLayerRecord{data: obu, flags: flags}
	unit.nextSpatial++
	if unit.nextSpatial != 3 {
		return nil
	}
	return b.writeCameraTemporalUnit()
}

func (b *bridge) discardCameraTemporalUnit() {
	b.cameraUnit = cameraTemporalUnit{}
}

// writeCameraTemporalUnit sends all three spatial layers together or drops the complete unit.
func (b *bridge) writeCameraTemporalUnit() (result error) {
	unit := b.cameraUnit
	if !unit.active || unit.nextSpatial != 3 || unit.fps < 1 {
		b.discardCameraTemporalUnit()
		return errors.New("camera temporal unit is incomplete")
	}
	defer func() {
		b.cameraTimestamp += uint32(90000 / unit.fps)
		b.discardCameraTemporalUnit()
	}()
	restartGeneration := b.cameraRestartGeneration.Load()
	if b.cameraNeedsKeyframe.Load() && unit.layers[0].flags&1 == 0 {
		return nil
	}
	if b.cameraMarkingID == 0 {
		b.cameraNeedsKeyframe.Store(true)
		return errors.New("camera frame marking extension was not negotiated")
	}
	if !b.transportReadyForMedia() {
		b.cameraNeedsKeyframe.Store(true)
		return nil
	}
	for spatial := range unit.layers {
		packets := (&codecs.AV1Payloader{}).Payload(videoMTU, unit.layers[spatial].data)
		if len(packets) == 0 {
			b.cameraNeedsKeyframe.Store(true)
			return fmt.Errorf("AV1 payloader produced no camera packets for spatial layer %d", spatial)
		}
		for index, payload := range packets {
			lastPacket := index == len(packets)-1
			flags := unit.layers[spatial].flags
			packet := &rtp.Packet{Header: rtp.Header{Version: 2, SequenceNumber: b.cameraSeq,
				Timestamp: b.cameraTimestamp, Marker: spatial == 2 && lastPacket}}
			packet.Payload = payload
			first := unit.temporal & 0x07
			if index == 0 {
				first |= 0x80
			}
			if lastPacket {
				first |= 0x40
			}
			if flags&1 != 0 {
				first |= 0x20
			}
			if err := packet.Header.SetExtension(b.cameraMarkingID, []byte{first, byte(spatial) & 0x07}); err != nil {
				b.cameraNeedsKeyframe.Store(true)
				return fmt.Errorf("set camera frame marking: %w", err)
			}
			b.cameraSeq++
			if err := b.cameraTrack.WriteRTP(packet); err != nil {
				b.cameraNeedsKeyframe.Store(true)
				if !b.transportReadyForMedia() {
					return nil
				}
				return fmt.Errorf("write camera RTP packet: %w", err)
			}
		}
	}
	if b.cameraRestartGeneration.Load() == restartGeneration && b.transportReadyForMedia() {
		b.cameraNeedsKeyframe.Store(false)
		if b.cameraRestartGeneration.Load() != restartGeneration || !b.transportReadyForMedia() {
			b.cameraNeedsKeyframe.Store(true)
		}
	}
	return nil
}
