package main

import (
	"bufio"
	"encoding/json"
	"os"
)

// Separate signal handlers from CoreCLR. stdin and stdout are private pipes
// owned by one desktop instance. Parent exit closes stdin and all listeners.
type command struct {
	Op    string
	Value string
	Port  int
	Nonce []byte
}

type reply struct {
	Code    int
	Payload []byte
}

func request(c command) reply {
	if c.Op == "path" {
		return reply{Code: pathOf(c.Value, c.Port)}
	}
	if len(c.Nonce) != 32 {
		return reply{}
	}
	switch c.Op {
	case "dial":
		return reply{Code: openBridge(c.Value, c.Port, c.Nonce)}
	case "listen":
		result := make([]byte, 2048)
		code := listenBridge(c.Value, c.Port, c.Nonce, result)
		return reply{Code: code, Payload: result}
	case "stop":
		stopBridge(c.Nonce)
		return reply{Code: 1}
	}
	return reply{}
}

func main() {
	in := bufio.NewScanner(os.Stdin)
	in.Buffer(nil, 8192)
	out := json.NewEncoder(os.Stdout)
	for in.Scan() {
		var c command
		if json.Unmarshal(in.Bytes(), &c) != nil || out.Encode(request(c)) != nil {
			return
		}
	}
}
