package main

import (
	"fmt"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

var preserveService bool

func serviceImageMatches(image, dir string) bool {
	path := strings.TrimPrefix(strings.Trim(image, "\""), `\??\`)
	return strings.EqualFold(path, filepath.Join(dir, "WinDivert64.sys"))
}

// WinDivert's DLL can leave the demand-start service running after the
// last handle closes. Only stop an instance loaded from our probe directory.
func stopOwned(dir string) error {
	m, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer m.Disconnect()
	s, err := m.OpenService("WinDivert")
	if err == windows.ERROR_SERVICE_DOES_NOT_EXIST {
		return nil
	}
	if err != nil {
		return err
	}
	defer s.Close()
	cfg, err := s.Config()
	if err != nil {
		return err
	}
	if !serviceImageMatches(cfg.BinaryPathName, dir) {
		return fmt.Errorf("refusing to stop service outside the application directory")
	}
	st, err := s.Query()
	if err != nil {
		return err
	}
	if st.State == svc.Running {
		st, err = s.Control(svc.Stop)
		if err != nil {
			return err
		}
	}
	deadline := time.Now().Add(4 * time.Second)
	for st.State != svc.Stopped {
		if time.Now().After(deadline) {
			return fmt.Errorf("driver still active")
		}
		time.Sleep(100 * time.Millisecond)
		st, err = s.Query()
		if err != nil {
			return err
		}
	}
	if preserveService {
		return nil
	}
	err = s.Delete()
	if err == windows.ERROR_SERVICE_MARKED_FOR_DELETE {
		return nil
	}
	return err
}
