// The direct media gate sits below the NACK and bandwidth interceptors so a lease
// suspension also blocks retransmissions and padding. ICE and RTCP stay available.
package main

import (
	"sync/atomic"

	"github.com/pion/interceptor"
	"github.com/pion/rtp"
)

type directMediaGate struct {
	interceptor.NoOp
	epoch *atomic.Uint64
}

func (g *directMediaGate) NewInterceptor(string) (interceptor.Interceptor, error) {
	return g, nil
}

func (g *directMediaGate) BindLocalStream(_ *interceptor.StreamInfo, writer interceptor.RTPWriter) interceptor.RTPWriter {
	return interceptor.RTPWriterFunc(func(header *rtp.Header, payload []byte, attributes interceptor.Attributes) (int, error) {
		if g.epoch.Load()&1 != 0 {
			return 0, nil
		}
		return writer.Write(header, payload, attributes)
	})
}
