package enroll

import (
	"context"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"

	"github.com/somama12/hostlight/src/agent/internal/hostinfo"
)

func TestCredentialsRoundTripAndPermissions(t *testing.T) {
	dir := filepath.Join(t.TempDir(), "state")
	if _, err := LoadCredentials(dir); !errors.Is(err, ErrNotEnrolled) {
		t.Fatalf("err = %v", err)
	}
	in := &Credentials{AgentID: "a1", AgentKey: "hlak_secret", ServerURL: "https://x"}
	if err := SaveCredentials(dir, in); err != nil {
		t.Fatal(err)
	}
	st, err := os.Stat(filepath.Join(dir, CredentialsFile))
	if err != nil {
		t.Fatal(err)
	}
	if st.Mode().Perm() != 0o600 {
		t.Errorf("mode = %v, want 0600", st.Mode().Perm())
	}
	out, err := LoadCredentials(dir)
	if err != nil || out.AgentKey != "hlak_secret" || out.AgentID != "a1" {
		t.Fatalf("got %+v %v", out, err)
	}
}

func TestEnrollAndHeartbeat(t *testing.T) {
	var gotEnroll enrollRequest
	var gotAuth string
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/v1/agents/enroll":
			_ = json.NewDecoder(r.Body).Decode(&gotEnroll)
			if gotEnroll.Token != "hlet_good" {
				w.Header().Set("Content-Type", "application/problem+json")
				w.WriteHeader(http.StatusUnauthorized)
				_, _ = w.Write([]byte(`{"title":"Unauthorized","detail":"enrollment token is invalid or expired"}`))
				return
			}
			_, _ = w.Write([]byte(`{"agent_id":"id-1","agent_key":"hlak_k"}`))
		case "/api/v1/agents/heartbeat":
			gotAuth = r.Header.Get("Authorization")
			w.WriteHeader(http.StatusNoContent)
		}
	}))
	defer srv.Close()
	c := &Client{ServerURL: srv.URL, HTTP: srv.Client(), UserAgent: "t"}
	host := hostinfo.Info{HostName: "h", MachineID: "m"}

	if _, err := c.Enroll(context.Background(), "hlet_bad", "1", host); !errors.Is(err, ErrUnauthorized) ||
		err.Error() != "enroll: unauthorized: HTTP 401: enrollment token is invalid or expired" {
		t.Fatalf("err = %v", err)
	}
	cr, err := c.Enroll(context.Background(), "hlet_good", "1", host)
	if err != nil || cr.AgentID != "id-1" || cr.AgentKey != "hlak_k" || gotEnroll.Host.MachineID != "m" {
		t.Fatalf("cr=%+v err=%v req=%+v", cr, err, gotEnroll)
	}
	if err := c.Heartbeat(context.Background(), "hlak_k", "1", host, Status{}); err != nil || gotAuth != "Bearer hlak_k" {
		t.Fatalf("heartbeat err=%v auth=%q", err, gotAuth)
	}
}
