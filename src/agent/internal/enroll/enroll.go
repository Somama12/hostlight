// Package enroll exchanges a one-time enrollment token for a long-lived agent
// key, stores the credentials, and sends heartbeats.
package enroll

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/hostinfo"
)

// CredentialsFile is the name of the credentials file inside the state directory.
const CredentialsFile = "credentials.json"

// Credentials identify this agent to the server.
type Credentials struct {
	AgentID    string    `json:"agent_id"`
	AgentKey   string    `json:"agent_key"`
	ServerURL  string    `json:"server_url"`
	EnrolledAt time.Time `json:"enrolled_at"`
}

// ErrNotEnrolled means no credentials file exists.
var ErrNotEnrolled = errors.New("agent is not enrolled")

// ErrUnauthorized means the server rejected the token or key.
var ErrUnauthorized = errors.New("unauthorized")

// LoadCredentials reads the credentials from dir.
func LoadCredentials(dir string) (*Credentials, error) {
	b, err := os.ReadFile(filepath.Join(dir, CredentialsFile))
	if errors.Is(err, os.ErrNotExist) {
		return nil, ErrNotEnrolled
	}
	if err != nil {
		return nil, err
	}
	var c Credentials
	if err := json.Unmarshal(b, &c); err != nil {
		return nil, fmt.Errorf("parse %s: %w", CredentialsFile, err)
	}
	if c.AgentID == "" || c.AgentKey == "" {
		return nil, fmt.Errorf("%s is incomplete", CredentialsFile)
	}
	return &c, nil
}

// SaveCredentials writes c to dir with mode 0600, atomically.
func SaveCredentials(dir string, c *Credentials) error {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	b, err := json.MarshalIndent(c, "", "  ")
	if err != nil {
		return err
	}
	tmp, err := os.CreateTemp(dir, ".credentials-*")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	if err := tmp.Chmod(0o600); err != nil {
		tmp.Close()
		return err
	}
	if _, err := tmp.Write(b); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Sync(); err != nil {
		tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), filepath.Join(dir, CredentialsFile))
}

// Client talks to the agent control API.
type Client struct {
	ServerURL string
	HTTP      *http.Client
	UserAgent string
}

type enrollRequest struct {
	Token        string        `json:"token"`
	AgentVersion string        `json:"agent_version"`
	Host         hostinfo.Info `json:"host"`
}

type enrollResponse struct {
	AgentID  string `json:"agent_id"`
	AgentKey string `json:"agent_key"`
}

// Enroll exchanges token for credentials.
func (c *Client) Enroll(ctx context.Context, token, version string, host hostinfo.Info) (*Credentials, error) {
	var resp enrollResponse
	if err := c.post(ctx, "/api/v1/agents/enroll", "", enrollRequest{Token: token, AgentVersion: version, Host: host}, &resp); err != nil {
		return nil, fmt.Errorf("enroll: %w", err)
	}
	if resp.AgentID == "" || resp.AgentKey == "" {
		return nil, errors.New("enroll: server returned an incomplete response")
	}
	return &Credentials{AgentID: resp.AgentID, AgentKey: resp.AgentKey, ServerURL: c.ServerURL, EnrolledAt: time.Now().UTC()}, nil
}

// Status is the agent health summary sent with each heartbeat.
type Status struct {
	BufferedBatches int    `json:"buffered_batches"`
	BufferedBytes   int    `json:"buffered_bytes"`
	DroppedPoints   uint64 `json:"dropped_points"`
	SentPoints      uint64 `json:"sent_points"`
	FailedSends     uint64 `json:"failed_sends"`
	RejectedPoints  uint64 `json:"rejected_points"`
}

type heartbeatRequest struct {
	AgentVersion string        `json:"agent_version"`
	Host         hostinfo.Info `json:"host"`
	Status       Status        `json:"status"`
}

// Heartbeat reports liveness, host details and agent health.
func (c *Client) Heartbeat(ctx context.Context, key, version string, host hostinfo.Info, st Status) error {
	return c.post(ctx, "/api/v1/agents/heartbeat", key, heartbeatRequest{AgentVersion: version, Host: host, Status: st}, nil)
}

func (c *Client) post(ctx context.Context, path, key string, body, out any) error {
	b, err := json.Marshal(body)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, c.ServerURL+path, bytes.NewReader(b))
	if err != nil {
		return err
	}
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("User-Agent", c.UserAgent)
	if key != "" {
		req.Header.Set("Authorization", "Bearer "+key)
	}
	resp, err := c.HTTP.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	data, _ := io.ReadAll(io.LimitReader(resp.Body, 1<<20))
	if resp.StatusCode == http.StatusUnauthorized || resp.StatusCode == http.StatusForbidden {
		return fmt.Errorf("%w: HTTP %d: %s", ErrUnauthorized, resp.StatusCode, problemDetail(data))
	}
	if resp.StatusCode < 200 || resp.StatusCode > 299 {
		return fmt.Errorf("HTTP %d: %s", resp.StatusCode, problemDetail(data))
	}
	if out != nil {
		return json.Unmarshal(data, out)
	}
	return nil
}

// problemDetail extracts the "detail" or "title" of an RFC 9457 problem response.
func problemDetail(b []byte) string {
	var p struct{ Title, Detail string }
	if json.Unmarshal(b, &p) == nil {
		if p.Detail != "" {
			return p.Detail
		}
		if p.Title != "" {
			return p.Title
		}
	}
	if len(b) > 200 {
		b = b[:200]
	}
	return string(b)
}
