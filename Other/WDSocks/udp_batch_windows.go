package main

// A relay lends its packet to the leader of its fresh IP Helper read and
// waits on tableRead.ready. No two replies here belong to the same relay.
type firstReply struct {
	out                  *batch
	flow                 tuple
	id                   owner
	revision, generation uint64
	stop                 <-chan struct{}
	sent                 bool
	err                  error
}

// Reuse the owner's existing collection window. Never wait to fill a send.
// If any binding changes while assembling the group, leave the originals
// untouched for the normal per-association recheck.
func (r *receiverTable) sendFirst(p *proxy, q *tableRead, flush func() error) {
	var pending [batchSize]*firstReply
	b := &r.group
	b.data, b.addr = b.data[:0], b.addr[:0]
	for _, head := range q.checks {
		for c := head; c != nil && len(b.addr) < len(pending); c = c.next {
			f := c.first
			if f == nil || !c.allowed() {
				continue
			}
			if len(b.addr) == 0 {
				b.d, b.h = f.out.d, f.out.h
			}
			if f.out.h != b.h || f.out.d != b.d {
				continue
			}
			if p.idx.bucket(f.flow.src.Port()).generation.Load() != f.generation {
				latest := p.idx.lookup(f.flow, 1<<63-1)
				if latest.owner != f.id || latest.revision != f.revision {
					continue
				}
				f.generation = latest.generation
			}
			pending[len(b.addr)] = f
			b.appendPacket(f.out.addr[0], f.out.data)
		}
	}
	n := len(b.addr)
	if n < 2 || p.ctx.Err() != nil {
		return
	}
	for _, f := range pending[:n] {
		select {
		case <-f.stop:
			return
		default:
		}
		if p.idx.bucket(f.flow.src.Port()).generation.Load() != f.generation {
			return
		}
	}
	err := flush()
	r.grouped += n
	r.flushes++
	for _, f := range pending[:n] {
		// Do not resubmit a partial or failed send.
		f.sent, f.err = true, err
		f.out.addr = f.out.addr[:0]
		f.out.data = f.out.data[:0]
	}
}
