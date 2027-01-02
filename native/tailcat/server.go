package main

import (
	"agora.local/tunnel/internal/tunnel"
	"context"
	"encoding/json"
	tc "github.com/tailscale/tailcat"
	"io"
	"net"
	"sync"
	"time"
)

var listeners sync.Map

// The application owns the private profile and a temporary loopback listener.
// An unguessable per-listener nonce authenticates each inbound bridge before TLS.
func listenBridge(state string, port int, secret []byte, out []byte) int {
	if port < 1 || port > 65535 {
		return 0
	}
	l, identity, address, err := tunnel.Listen(context.Background(), []byte(state), 39453)
	if err != nil {
		return 0
	}
	record, _ := json.Marshal([]string{string(identity), address})
	if len(record) >= 2048 {
		l.Close()
		return 0
	}
	copy(out, append(record, 0))
	if _, exists := listeners.LoadOrStore(string(secret), l); exists {
		l.Close()
		return 0
	}
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			go relay(c, secret, int(port))
		}
	}()
	return 1
}

func relay(remote net.Conn, secret []byte, port int) {
	defer remote.Close()
	local, e := net.DialTimeout("tcp4", (&net.TCPAddr{IP: net.IPv4(127, 0, 0, 1), Port: port}).String(), 2*time.Second)
	if e != nil {
		return
	}
	defer local.Close()
	local.SetDeadline(time.Now().Add(3 * time.Second))
	if _, err := local.Write(secret); err != nil {
		return
	}
	var reply [1]byte
	if _, err := io.ReadFull(local, reply[:]); err != nil || reply[0] != 1 {
		return
	}
	local.SetDeadline(time.Time{})
	tc.ProxyConns(local, remote)
}

func stopBridge(secret []byte) {
	if l, ok := listeners.LoadAndDelete(string(secret)); ok {
		l.(net.Listener).Close()
	}
}
