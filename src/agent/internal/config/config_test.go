package config

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func noEnv(string) string { return "" }

func write(t *testing.T, s string) string {
	t.Helper()
	p := filepath.Join(t.TempDir(), "agent.yaml")
	if err := os.WriteFile(p, []byte(s), 0o600); err != nil {
		t.Fatal(err)
	}
	return p
}

func TestLoadDefaultsAndFile(t *testing.T) {
	c, err := Load(write(t, "server_url: https://hl.example.com/\nlabels:\n  deployment.environment.name: prod\n"), noEnv)
	if err != nil {
		t.Fatal(err)
	}
	if c.ServerURL != "https://hl.example.com" || c.Interval != 15*time.Second || c.StateDir != "/var/lib/hostlight" ||
		c.Buffer.MaxBytes != 64<<20 || c.Buffer.MaxAge != 2*time.Hour || c.Labels["deployment.environment.name"] != "prod" {
		t.Errorf("config = %+v", c)
	}
}

func TestEnvOverridesFile(t *testing.T) {
	env := map[string]string{"HOSTLIGHT_SERVER_URL": "http://localhost:8080", "HOSTLIGHT_INSECURE": "true", "HOSTLIGHT_INTERVAL": "5s"}
	c, err := Load(write(t, "server_url: https://other\n"), func(k string) string { return env[k] })
	if err != nil {
		t.Fatal(err)
	}
	if c.ServerURL != "http://localhost:8080" || !c.Insecure || c.Interval != 5*time.Second {
		t.Errorf("config = %+v", c)
	}
}

func TestValidation(t *testing.T) {
	cases := map[string]string{
		"":                                    "server_url is required",
		"server_url: http://x":                "plain http",
		"server_url: https://x\ninterval: 1s": "between 5s and 300s",
		"server_url: https://x\nlabels: {'1bad': v}": "label key",
		"server_url: https://x\nunknown_key: 1":      "field unknown_key not found",
		"server_url: ftp://x":                        "not supported",
	}
	for in, want := range cases {
		_, err := Load(write(t, in), noEnv)
		if err == nil || !strings.Contains(err.Error(), want) {
			t.Errorf("%q: err = %v, want %q", in, err, want)
		}
	}
}

func TestMissingTokenFileIsAllowedAfterEnrollment(t *testing.T) {
	missing := filepath.Join(t.TempDir(), "deleted-after-enrollment")
	c, err := Load(write(t, "server_url: https://x\nenrollment_token_file: "+missing+"\n"), noEnv)
	if err != nil {
		t.Fatal(err)
	}
	if c.EnrollmentToken != "" {
		t.Errorf("token = %q", c.EnrollmentToken)
	}
	dir := t.TempDir()
	if _, err := Load(write(t, "server_url: https://x\nenrollment_token_file: "+dir+"\n"), noEnv); err == nil {
		t.Error("a token path that cannot be read (a directory) must still fail")
	}
}

func TestTokenFile(t *testing.T) {
	tok := filepath.Join(t.TempDir(), "token")
	if err := os.WriteFile(tok, []byte("hlet_abc\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	c, err := Load(write(t, "server_url: https://x\nenrollment_token_file: "+tok+"\n"), noEnv)
	if err != nil {
		t.Fatal(err)
	}
	if c.EnrollmentToken != "hlet_abc" {
		t.Errorf("token = %q", c.EnrollmentToken)
	}
}
