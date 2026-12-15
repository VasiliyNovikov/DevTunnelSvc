//go:build js && wasm

package main

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net"
	"syscall/js"
	"time"

	"github.com/coder/websocket"
	"github.com/coder/websocket/wsjson"
	"golang.org/x/crypto/ssh"
)

type hello struct {
	Username    string
	PublicKey   []byte
	Fingerprint string
}

type reply struct {
	Signature []byte
	Error     string
}

type terminal struct {
	ui js.Value
	context.Context
	socket *websocket.Conn
	signed chan reply
}

func main() {
	ui := js.Global().Get("relayTerminal")
	if err := connect(ui); err != nil {
		ui.Call("failed", err.Error())
	} else {
		ui.Call("closed")
	}
}

func connect(ui js.Value) error {
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	ws, _, err := websocket.Dial(ctx, ui.Get("url").String(), nil)
	if err != nil {
		return errors.New("Connection expired or unavailable. Reconnect from the dashboard.")
	}
	defer ws.CloseNow()
	var greeting hello
	if wsjson.Read(ctx, ws, &greeting) != nil {
		return errors.New("The host did not accept the connection.")
	}
	t := &terminal{ui, ctx, ws, make(chan reply, 1)}
	client, bridge := net.Pipe()
	defer client.Close()
	defer bridge.Close()
	go t.receive(bridge, cancel)
	go t.send(bridge, cancel)
	return t.open(client, greeting)
}

// SSH remains encrypted between this browser and sshd. Only the in-band
// authentication exchange uses text frames, never the terminal data.
func (t *terminal) receive(conn net.Conn, cancel context.CancelFunc) {
	defer cancel()
	defer conn.Close()
	for {
		kind, data, err := t.socket.Read(t.Context)
		if err != nil {
			return
		}
		if kind == websocket.MessageText {
			var result reply
			if json.Unmarshal(data, &result) != nil {
				return
			}
			select {
			case t.signed <- result:
			default:
				return
			}
		} else if _, err := conn.Write(data); err != nil || len(data) == 0 {
			return
		}
	}
}

func (t *terminal) send(conn net.Conn, cancel context.CancelFunc) {
	defer cancel()
	defer conn.Close()
	block := make([]byte, 16*1024)
	for {
		n, err := conn.Read(block)
		if err != nil || t.socket.Write(t.Context, websocket.MessageBinary, block[:n]) != nil {
			return
		}
	}
}

type vaultSigner struct {
	terminal *terminal
	public   ssh.PublicKey
	host     string
}

func (s *vaultSigner) PublicKey() ssh.PublicKey { return s.public }

func (s *vaultSigner) Sign(io.Reader, []byte) (*ssh.Signature, error) {
	return nil, errors.New("RSA SHA-2 is required.")
}

func (s *vaultSigner) SignWithAlgorithm(_ io.Reader, data []byte, algorithm string) (*ssh.Signature, error) {
	var auth struct {
		Session []byte
		Rest    []byte `ssh:"rest"`
	}
	if ssh.Unmarshal(data, &auth) != nil || s.host == "" {
		return nil, errors.New("Invalid SSH authentication exchange.")
	}
	// The relay independently constructs the SSH login from its original grant.
	request := struct {
		Session   []byte `json:"session"`
		Host      string `json:"host"`
		Algorithm string `json:"algorithm"`
	}{auth.Session, s.host, algorithm}
	t := s.terminal
	if err := wsjson.Write(t.Context, t.socket, request); err != nil {
		return nil, err
	}
	select {
	case r := <-t.signed:
		if r.Error != "" {
			t.ui.Call("failed", r.Error)
			return nil, errors.New("Signing failed.")
		}
		sig := &ssh.Signature{Format: algorithm, Blob: r.Signature}
		return sig, s.public.Verify(data, sig)
	case <-t.Done():
		return nil, t.Err()
	}
}

func (t *terminal) open(conn net.Conn, greeting hello) error {
	public, err := ssh.ParsePublicKey(greeting.PublicKey)
	if err != nil {
		return errors.New("Invalid SSH public key.")
	}
	key := &vaultSigner{terminal: t, public: public}
	signer, err := ssh.NewSignerWithAlgorithms(key, []string{ssh.KeyAlgoRSASHA512, ssh.KeyAlgoRSASHA256})
	if err != nil {
		return errors.New("RSA SHA-2 is required.")
	}
	config := &ssh.ClientConfig{
		User:              greeting.Username,
		Auth:              []ssh.AuthMethod{ssh.PublicKeys(signer)},
		Config:            ssh.Config{KeyExchanges: []string{ssh.KeyExchangeCurve25519, ssh.KeyExchangeECDHP256, ssh.KeyExchangeECDHP384, ssh.KeyExchangeECDHP521}},
		HostKeyAlgorithms: []string{ssh.KeyAlgoED25519, ssh.KeyAlgoECDSA256, ssh.KeyAlgoECDSA384, ssh.KeyAlgoECDSA521, ssh.KeyAlgoRSASHA512, ssh.KeyAlgoRSASHA256},
		HostKeyCallback: func(_ string, _ net.Addr, host ssh.PublicKey) error {
			fingerprint := ssh.FingerprintSHA256(host)
			if !t.ui.Call("verify", greeting.Fingerprint, fingerprint).Bool() {
				return errors.New("SSH host not trusted.")
			}
			key.host = fingerprint
			return nil
		},
	}
	conn.SetDeadline(time.Now().Add(2 * time.Minute))
	c, channels, requests, err := ssh.NewClientConn(conn, "tunnel", config)
	if err != nil {
		return errors.New("SSH sign-in failed. Check the host fingerprint, username and authorized public key.")
	}
	conn.SetDeadline(time.Time{})
	client := ssh.NewClient(c, channels, requests)
	defer client.Close()
	session, err := client.NewSession()
	if err != nil {
		return errors.New("The SSH server refused a terminal session.")
	}
	defer session.Close()
	return t.shell(session)
}

func (t *terminal) Write(data []byte) (int, error) {
	out := js.Global().Get("Uint8Array").New(len(data))
	js.CopyBytesToJS(out, data)
	t.ui.Call("write", out)
	return len(data), nil
}

func (t *terminal) shell(s *ssh.Session) error {
	s.Stdout, s.Stderr = t, t
	stdin, err := s.StdinPipe()
	if err != nil {
		return err
	}
	if s.RequestPty("xterm-256color", t.ui.Get("rows").Int(), t.ui.Get("cols").Int(), ssh.TerminalModes{}) != nil || s.Shell() != nil {
		return errors.New("The SSH server refused an interactive shell.")
	}
	input := make(chan string, 64)
	write := js.FuncOf(func(_ js.Value, args []js.Value) any {
		select {
		case input <- args[0].String():
		default:
			t.ui.Call("failed", "Terminal input buffer full.")
			go s.Close()
		}
		return nil
	})
	defer write.Release()
	resize := js.FuncOf(func(_ js.Value, args []js.Value) any {
		go s.WindowChange(args[0].Int(), args[1].Int())
		return nil
	})
	defer resize.Release()
	t.ui.Call("ready", write, resize)
	defer t.ui.Call("detach")
	go func() {
		for {
			select {
			case text := <-input:
				if _, err := io.WriteString(stdin, text); err != nil {
					return
				}
			case <-t.Done():
				return
			}
		}
	}()
	if err := s.Wait(); err != nil {
		return errors.New("SSH session ended unexpectedly.")
	}
	return nil
}
