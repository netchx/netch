package main

import (
	"crypto/sha256"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc/mgr"
)

// WinDivert 2.2.2-A x64, WINDIVERT_ADDRESS layout in windivert.h.
type address struct {
	Stamp        int64
	Layer, Event byte
	Flags        uint16
	Reserved     uint32
	Data         [64]byte
}

type divert struct {
	reorderedRuns                       atomic.Uint64
	tcpActive                           *atomic.Int64
	udpUntil                            atomic.Int64
	merged                              atomic.Uint64
	pipelined                           atomic.Uint64
	tcpPackets                          [2]atomic.Uint64
	dll                                 *windows.DLL
	rx, tx, events                      ioCounts
	open, recvEx, send, shutdown, close *windows.Proc
	handles                             []uintptr
	networkHandles                      []windows.Handle
	wg                                  sync.WaitGroup
}

func verify(dir string) error {
	for name, want := range map[string]string{
		"WinDivert.dll":   "c1e060ee19444a259b2162f8af0f3fe8c4428a1c6f694dce20de194ac8d7d9a2",
		"WinDivert64.sys": "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2",
	} {
		b, err := os.ReadFile(filepath.Join(dir, name))
		if err != nil {
			return err
		}
		if fmt.Sprintf("%x", sha256.Sum256(b)) != want {
			return fmt.Errorf("%s does not match pinned SDK", name)
		}
	}
	return nil
}

func loadSDK(dir string) (*divert, error) {
	if unsafe.Sizeof(uintptr(0)) != 8 || unsafe.Sizeof(address{}) != 80 {
		return nil, fmt.Errorf("requires Windows amd64")
	}
	if !windows.GetCurrentProcessToken().IsElevated() {
		return nil, fmt.Errorf("run in an elevated isolated VM")
	}
	m, err := mgr.Connect()
	if err != nil {
		return nil, err
	}
	defer m.Disconnect()
	for _, name := range []string{"WinDivert", "WinDivert1.4", "WinDivert14", "PortmasterKext", "netfilter2"} {
		s, e := m.OpenService(name)
		if e == nil {
			status, queryErr := s.Query()
			if queryErr == nil && status.State == windows.SERVICE_STOPPED {
				if name == "WinDivert" {
					cfg, err := s.Config()
					if err != nil || !serviceImageMatches(cfg.BinaryPathName, dir) {
						s.Close()
						return nil, fmt.Errorf("different WinDivert registration")
					}
					preserveService = true
				}
				s.Close()
				continue
			}
			s.Close()
			return nil, fmt.Errorf("service %s already exists", name)
		}
		if e != windows.ERROR_SERVICE_DOES_NOT_EXIST {
			return nil, e
		}
	}
	dll, err := windows.LoadDLL(filepath.Join(dir, "WinDivert.dll"))
	if err != nil {
		return nil, err
	}
	return &divert{dll: dll, open: dll.MustFindProc("WinDivertOpen"), recvEx: dll.MustFindProc("WinDivertRecvEx"), send: dll.MustFindProc("WinDivertSendEx"), shutdown: dll.MustFindProc("WinDivertShutdown"), close: dll.MustFindProc("WinDivertClose")}, nil
}

// A previous WFP registration can outlive a stop/start boundary. Retry
// only the first open, never rebuild a partially active filter set.
func openDriver(open func() (uintptr, error), wait func(time.Duration)) (uintptr, error) {
	delays := [...]time.Duration{100 * time.Millisecond, 300 * time.Millisecond, 800 * time.Millisecond}
	for attempt := 0; ; attempt++ {
		h, err := open()
		if err == nil || attempt == len(delays) ||
			(err != windows.Errno(windows.FWP_E_ALREADY_EXISTS) && err != windows.Errno(0xc0220009)) {
			return h, err
		}
		fmt.Printf("RETRY WinDivertOpen WFP conflict attempt=%d delay=%v\n", attempt+1, delays[attempt])
		wait(delays[attempt])
	}
}
func (d *divert) start(filter string, layer uintptr, tcpNetwork bool, callback func(*batch, address, []byte) error, fail chan<- error) error {
	flags := uintptr(0)
	if layer != 0 {
		flags = 5
	} // SNIFF | RECV_ONLY for SOCKET and FLOW
	p, err := windows.BytePtrFromString(filter)
	if err != nil {
		return err
	}
	// Check UDP before the TCP port filters during mixed traffic.
	priority := uintptr(0)
	if layer == 0 && !tcpNetwork {
		priority = 100
	}
	open := func() (uintptr, error) {
		h, _, e := d.open.Call(uintptr(unsafe.Pointer(p)), layer, priority, flags)
		if h == ^uintptr(0) || h == 0 {
			return 0, e
		}
		return h, nil
	}
	var h uintptr
	if len(d.handles) == 0 {
		h, err = openDriver(open, time.Sleep)
	} else {
		h, err = open()
	}
	if err != nil {
		return fmt.Errorf("open layer %d %q: %w", layer, filter, err)
	}
	if layer == 0 {
		d.networkHandles = append(d.networkHandles, windows.Handle(h))
	}
	d.handles = append(d.handles, h)
	d.wg.Add(1)
	go func() {
		defer d.wg.Done()
		if layer == 0 {
			if e := d.network(h, tcpNetwork, callback); e != nil {
				fail <- e
			}
			return
		}
		var events [batchSize]address
		var size uint32
		for {
			size = addressSize * batchSize
			ok, _, err := d.recvEx.Call(h, 0, 0, 0, 0, uintptr(unsafe.Pointer(&events[0])), uintptr(unsafe.Pointer(&size)), 0)
			if ok == 0 {
				if err != windows.ERROR_NO_DATA {
					fail <- fmt.Errorf("recv layer %d: %w", layer, err)
				}
				return
			}
			if size == 0 || size > addressSize*batchSize || size%addressSize != 0 {
				fail <- fmt.Errorf("bad layer %d event length %d", layer, size)
				return
			}
			d.events.add(int(size / addressSize))
			for _, a := range events[:size/addressSize] {
				if err := callback(nil, a, nil); err != nil {
					fail <- err
					return
				}
			}
		}
	}()
	return nil
}
func (d *divert) stop(drain func()) error {
	var result error
	for _, h := range d.handles {
		if ok, _, e := d.shutdown.Call(h, 1); ok == 0 {
			result = fmt.Errorf("shutdown: %w", e)
		}
	}
	d.wg.Wait()
	drain()
	for _, h := range d.handles {
		if ok, _, e := d.close.Call(h); ok == 0 {
			result = fmt.Errorf("close: %w", e)
		}
	}
	if err := d.dll.Release(); err != nil {
		return err
	}
	return result
}
