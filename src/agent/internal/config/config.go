// Package config loads and validates the agent configuration from a YAML file
// and HOSTLIGHT_* environment variables (environment wins).
package config

import (
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"

	"gopkg.in/yaml.v3"
)

// Config is the agent configuration.
type Config struct {
	// ServerURL is the base URL of the Hostlight server, e.g. https://hostlight.example.com.
	ServerURL string `yaml:"server_url"`
	// EnrollmentToken is used once, when no credentials exist yet.
	EnrollmentToken string `yaml:"enrollment_token"`
	// EnrollmentTokenFile is read instead of EnrollmentToken when set.
	EnrollmentTokenFile string `yaml:"enrollment_token_file"`
	// StateDir holds the agent credentials. Default /var/lib/hostlight.
	StateDir string `yaml:"state_dir"`
	// Interval between collections. 5 s to 300 s, default 15 s.
	Interval time.Duration `yaml:"interval"`
	// Insecure allows plain-HTTP server URLs. For local development only.
	Insecure bool `yaml:"insecure"`
	// CAFile is an extra PEM CA bundle for verifying the server certificate.
	CAFile string `yaml:"ca_file"`
	// Labels are added to every metric as resource attributes,
	// e.g. deployment.environment.name: production.
	Labels map[string]string `yaml:"labels"`

	Buffer struct {
		MaxBytes int           `yaml:"max_bytes"`
		MaxAge   time.Duration `yaml:"max_age"`
	} `yaml:"buffer"`

	Collectors struct {
		ExcludeInterfaces    []string `yaml:"exclude_interfaces"`
		ExcludeDisks         []string `yaml:"exclude_disks"`
		ExcludeFSTypes       []string `yaml:"exclude_fs_types"`
		ExcludeMountPrefixes []string `yaml:"exclude_mount_prefixes"`
	} `yaml:"collectors"`

	// HostProc, HostSys and HostRoot point at the host's file systems when the
	// agent runs in a container (e.g. /host/proc). Defaults /proc, /sys, /.
	HostProc string `yaml:"host_proc"`
	HostSys  string `yaml:"host_sys"`
	HostRoot string `yaml:"host_root"`

	LogLevel string `yaml:"log_level"`

	// Logs configures log collection (files and journald). Off unless files are
	// listed or journald is enabled.
	Logs Logs `yaml:"logs"`
}

// Logs is the log collection configuration.
type Logs struct {
	Files    []LogFile `yaml:"files"`
	Journald struct {
		Enabled bool     `yaml:"enabled"`
		Units   []string `yaml:"units"`
		// StartAt is "end" (default: new entries only on the first start) or "beginning".
		StartAt string `yaml:"start_at"`
		// Directory reads journal files from a directory instead of the system journal.
		Directory string `yaml:"directory"`
	} `yaml:"journald"`
	// SpoolMaxBytes bounds the on-disk queue of compressed batches. Default 256 MiB.
	SpoolMaxBytes int64 `yaml:"spool_max_bytes"`
}

// LogFile selects files to tail.
type LogFile struct {
	Paths   []string `yaml:"paths"`
	Exclude []string `yaml:"exclude"`
	Service string   `yaml:"service"`
	// StartAt is "end" (default: files present at the first start begin at their end) or "beginning".
	StartAt string `yaml:"start_at"`
	// MultilineStart is a regular expression for the first line of a record; other
	// lines (stack traces) are appended to the previous record.
	MultilineStart string            `yaml:"multiline_start"`
	Attributes     map[string]string `yaml:"attributes"`
}

// Enabled reports whether any log source is configured.
func (l Logs) Enabled() bool { return len(l.Files) > 0 || l.Journald.Enabled }

var labelKey = regexp.MustCompile(`^[a-zA-Z][a-zA-Z0-9_.\-]{0,127}$`)

// Load reads path (optional, "" skips the file) and applies environment overrides.
func Load(path string, env func(string) string) (*Config, error) {
	c := &Config{}
	if path != "" {
		b, err := os.ReadFile(path)
		if err != nil {
			return nil, fmt.Errorf("read config: %w", err)
		}
		dec := yaml.NewDecoder(strings.NewReader(string(b)))
		dec.KnownFields(true)
		if err := dec.Decode(c); err != nil && !errors.Is(err, io.EOF) {
			return nil, fmt.Errorf("parse %s: %w", path, err)
		}
	}
	if err := c.applyEnv(env); err != nil {
		return nil, err
	}
	c.setDefaults()
	if c.EnrollmentTokenFile != "" && c.EnrollmentToken == "" {
		// A missing file is fine: the token is only needed until the agent has enrolled,
		// and the installer deletes it afterwards. Without credentials the agent then
		// reports that no token is configured.
		b, err := os.ReadFile(c.EnrollmentTokenFile)
		switch {
		case errors.Is(err, fs.ErrNotExist):
		case err != nil:
			return nil, fmt.Errorf("read enrollment token file: %w", err)
		default:
			c.EnrollmentToken = strings.TrimSpace(string(b))
		}
	}
	return c, c.Validate()
}

func (c *Config) applyEnv(env func(string) string) error {
	set := func(name string, dst *string) {
		if v := env(name); v != "" {
			*dst = v
		}
	}
	set("HOSTLIGHT_SERVER_URL", &c.ServerURL)
	set("HOSTLIGHT_ENROLLMENT_TOKEN", &c.EnrollmentToken)
	set("HOSTLIGHT_ENROLLMENT_TOKEN_FILE", &c.EnrollmentTokenFile)
	set("HOSTLIGHT_STATE_DIR", &c.StateDir)
	set("HOSTLIGHT_CA_FILE", &c.CAFile)
	set("HOSTLIGHT_HOST_PROC", &c.HostProc)
	set("HOSTLIGHT_HOST_SYS", &c.HostSys)
	set("HOSTLIGHT_HOST_ROOT", &c.HostRoot)
	set("HOSTLIGHT_LOG_LEVEL", &c.LogLevel)
	if v := env("HOSTLIGHT_INTERVAL"); v != "" {
		d, err := time.ParseDuration(v)
		if err != nil {
			return fmt.Errorf("HOSTLIGHT_INTERVAL: %w", err)
		}
		c.Interval = d
	}
	if v := env("HOSTLIGHT_LOG_FILES"); v != "" {
		var paths []string
		for _, p := range strings.Split(v, ",") {
			if p = strings.TrimSpace(p); p != "" {
				paths = append(paths, p)
			}
		}
		c.Logs.Files = append(c.Logs.Files, LogFile{Paths: paths})
	}
	if v := env("HOSTLIGHT_JOURNALD"); v != "" {
		b, err := strconv.ParseBool(v)
		if err != nil {
			return fmt.Errorf("HOSTLIGHT_JOURNALD: %w", err)
		}
		c.Logs.Journald.Enabled = b
	}
	if v := env("HOSTLIGHT_INSECURE"); v != "" {
		b, err := strconv.ParseBool(v)
		if err != nil {
			return fmt.Errorf("HOSTLIGHT_INSECURE: %w", err)
		}
		c.Insecure = b
	}
	return nil
}

func (c *Config) setDefaults() {
	if c.StateDir == "" {
		c.StateDir = "/var/lib/hostlight"
	}
	if c.Interval == 0 {
		c.Interval = 15 * time.Second
	}
	if c.Buffer.MaxBytes == 0 {
		c.Buffer.MaxBytes = 64 << 20
	}
	if c.Buffer.MaxAge == 0 {
		c.Buffer.MaxAge = 2 * time.Hour
	}
	if c.HostProc == "" {
		c.HostProc = "/proc"
	}
	if c.HostSys == "" {
		c.HostSys = "/sys"
	}
	if c.HostRoot == "" {
		c.HostRoot = "/"
	}
	if c.LogLevel == "" {
		c.LogLevel = "info"
	}
	if c.Logs.SpoolMaxBytes == 0 {
		c.Logs.SpoolMaxBytes = 256 << 20
	}
	c.ServerURL = strings.TrimRight(c.ServerURL, "/")
}

// Validate checks the configuration and returns all problems found.
func (c *Config) Validate() error {
	var errs []error
	if c.ServerURL == "" {
		errs = append(errs, errors.New("server_url is required"))
	} else if u, err := url.Parse(c.ServerURL); err != nil || u.Host == "" {
		errs = append(errs, fmt.Errorf("server_url %q is not a valid URL", c.ServerURL))
	} else if u.Scheme == "http" && !c.Insecure {
		errs = append(errs, errors.New("server_url uses plain http; use https, or set insecure: true for local development only"))
	} else if u.Scheme != "http" && u.Scheme != "https" {
		errs = append(errs, fmt.Errorf("server_url scheme %q is not supported", u.Scheme))
	}
	if c.Interval < 5*time.Second || c.Interval > 300*time.Second {
		errs = append(errs, fmt.Errorf("interval %s must be between 5s and 300s", c.Interval))
	}
	if c.Buffer.MaxBytes < 1<<20 {
		errs = append(errs, errors.New("buffer.max_bytes must be at least 1 MiB"))
	}
	if c.Buffer.MaxAge < time.Minute {
		errs = append(errs, errors.New("buffer.max_age must be at least 1m"))
	}
	if len(c.Labels) > 32 {
		errs = append(errs, errors.New("at most 32 labels are allowed"))
	}
	for k, v := range c.Labels {
		if !labelKey.MatchString(k) {
			errs = append(errs, fmt.Errorf("label key %q is invalid", k))
		}
		if len(v) > 256 {
			errs = append(errs, fmt.Errorf("label %q value longer than 256 characters", k))
		}
	}
	errs = append(errs, c.Logs.validate()...)
	switch c.LogLevel {
	case "debug", "info", "warn", "error":
	default:
		errs = append(errs, fmt.Errorf("log_level %q must be debug, info, warn or error", c.LogLevel))
	}
	return errors.Join(errs...)
}

func (l Logs) validate() []error {
	var errs []error
	if len(l.Files) > 64 {
		errs = append(errs, errors.New("logs.files: at most 64 entries"))
	}
	for i, f := range l.Files {
		if len(f.Paths) == 0 {
			errs = append(errs, fmt.Errorf("logs.files[%d]: paths is required", i))
		}
		for _, p := range append(append([]string{}, f.Paths...), f.Exclude...) {
			if _, err := filepath.Match(p, ""); err != nil {
				errs = append(errs, fmt.Errorf("logs.files[%d]: bad pattern %q: %w", i, p, err))
			}
		}
		for _, p := range f.Paths {
			if !filepath.IsAbs(p) {
				errs = append(errs, fmt.Errorf("logs.files[%d]: path %q must be absolute", i, p))
			}
		}
		if f.StartAt != "" && f.StartAt != "end" && f.StartAt != "beginning" {
			errs = append(errs, fmt.Errorf("logs.files[%d]: start_at must be end or beginning", i))
		}
		if f.MultilineStart != "" {
			if _, err := regexp.Compile(f.MultilineStart); err != nil {
				errs = append(errs, fmt.Errorf("logs.files[%d]: multiline_start: %w", i, err))
			}
		}
		for k := range f.Attributes {
			if !labelKey.MatchString(k) {
				errs = append(errs, fmt.Errorf("logs.files[%d]: attribute key %q is invalid", i, k))
			}
		}
	}
	if s := l.Journald.StartAt; s != "" && s != "end" && s != "beginning" {
		errs = append(errs, errors.New("logs.journald.start_at must be end or beginning"))
	}
	if l.SpoolMaxBytes < 1<<20 {
		errs = append(errs, errors.New("logs.spool_max_bytes must be at least 1 MiB"))
	}
	return errs
}
