// Package logs collects log records from files and journald and ships them as
// OTLP logs. Records go through a disk spool; read positions (checkpoints) are
// saved together with the spooled batch, so a restart neither loses nor repeats
// records (ADR-018).
package logs

import (
	"regexp"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// MaxRecordBytes caps one record's body; longer lines are cut and marked.
const MaxRecordBytes = 64 * 1024

// Record is one log record.
type Record struct {
	Time     time.Time
	Observed time.Time
	Body     string
	SevNum   int32
	SevText  string
	Service  string
	Attrs    []metrics.Attr
}

// Checkpoint is a read position: a file (device, inode, offset and a fingerprint
// of its first bytes, so a reused inode is not mistaken for the old file) or a
// journald cursor.
type Checkpoint struct {
	Path    string `json:"path,omitempty"`
	Dev     uint64 `json:"dev,omitempty"`
	Inode   uint64 `json:"inode,omitempty"`
	Offset  int64  `json:"offset,omitempty"`
	FP      string `json:"fp,omitempty"`
	FPLen   int    `json:"fp_len,omitempty"`
	Cursor  string `json:"cursor,omitempty"`
	Deleted bool   `json:"deleted,omitempty"` // the source is gone; forget it
}

// Entry is a record (optional) plus the position after it.
type Entry struct {
	Rec *Record
	Key string
	Pos Checkpoint
}

// OpenTelemetry severity numbers.
const (
	SevTrace = 1
	SevDebug = 5
	SevInfo  = 9
	SevInfo2 = 10
	SevWarn  = 13
	SevError = 17
	SevFatal = 21
)

var (
	levelWord = regexp.MustCompile(`\b(TRACE|DEBUG|INFO|NOTICE|WARN|WARNING|ERROR|ERR|CRIT|CRITICAL|FATAL|PANIC|ALERT|EMERG|SEVERE)\b`)
	levelKV   = regexp.MustCompile(`(?i)(?:"(?:level|severity|lvl|loglevel)"\s*:\s*"|\b(?:level|severity|lvl)=)"?([a-z]+)`)
	bracketed = regexp.MustCompile(`(?i)\[(trace|debug|info|notice|warn|warning|error|err|crit|critical|fatal|panic)\]`)
)

// DetectSeverity guesses the severity of a log line from common formats:
// level=warn, "level":"error", [ERROR], or an upper-case level word near the start.
func DetectSeverity(line string) (int32, string) {
	head := line
	if len(head) > 256 {
		head = head[:256]
	}
	if m := levelKV.FindStringSubmatch(head); m != nil {
		if n := severityOf(m[1]); n > 0 {
			return n, strings.ToUpper(m[1])
		}
	}
	if m := bracketed.FindStringSubmatch(head); m != nil {
		return severityOf(m[1]), strings.ToUpper(m[1])
	}
	if m := levelWord.FindString(head); m != "" {
		return severityOf(m), m
	}
	return 0, ""
}

func severityOf(s string) int32 {
	switch strings.ToUpper(s) {
	case "TRACE", "TRC":
		return SevTrace
	case "DEBUG", "DBG":
		return SevDebug
	case "INFO", "INF", "INFORMATION":
		return SevInfo
	case "NOTICE":
		return SevInfo2
	case "WARN", "WARNING", "WRN":
		return SevWarn
	case "ERROR", "ERR", "SEVERE":
		return SevError
	case "CRIT", "CRITICAL", "FATAL", "PANIC", "ALERT", "EMERG":
		return SevFatal
	}
	return 0
}

var (
	isoStamp    = regexp.MustCompile(`^\[?(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:[.,]\d{1,9})?(?:Z|[+-]\d{2}:?\d{2})?)`)
	syslogStamp = regexp.MustCompile(`^([A-Z][a-z]{2} [ \d]\d \d{2}:\d{2}:\d{2})`)
)

// ParseTimestamp reads a timestamp at the start of a line: ISO 8601 / RFC 3339
// (local time when it has no zone) or the classic syslog form (current year).
// It returns false when there is none or it is implausible (more than 7 days old
// or 1 hour in the future), so the read time is used instead.
func ParseTimestamp(line string, now time.Time) (time.Time, bool) {
	var t time.Time
	var err error
	if m := isoStamp.FindStringSubmatch(line); m != nil {
		s := strings.Replace(m[1], ",", ".", 1)
		s = strings.Replace(s, " ", "T", 1)
		if strings.HasSuffix(s, "Z") || strings.LastIndexAny(s, "+-") > 10 {
			if len(s) > 5 && (s[len(s)-5] == '+' || s[len(s)-5] == '-') {
				s = s[:len(s)-2] + ":" + s[len(s)-2:] // +0100 -> +01:00
			}
			t, err = time.Parse(time.RFC3339Nano, s)
		} else {
			t, err = time.ParseInLocation("2006-01-02T15:04:05.999999999", s, now.Location())
		}
	} else if m := syslogStamp.FindStringSubmatch(line); m != nil {
		t, err = time.ParseInLocation("Jan _2 15:04:05", m[1], now.Location())
		if err == nil {
			t = t.AddDate(now.Year(), 0, 0)
			if t.After(now.Add(time.Hour)) {
				t = t.AddDate(-1, 0, 0) // December lines read in January
			}
		}
	} else {
		return time.Time{}, false
	}
	if err != nil || t.Before(now.Add(-7*24*time.Hour)) || t.After(now.Add(time.Hour)) {
		return time.Time{}, false
	}
	return t, true
}

// CleanBody makes a line valid UTF-8 (protobuf strings must be) and caps its size.
func CleanBody(b []byte) (string, bool) {
	cut := false
	if len(b) > MaxRecordBytes {
		b = b[:MaxRecordBytes]
		cut = true
	}
	s := string(b)
	if !utf8.ValidString(s) {
		s = strings.ToValidUTF8(s, "�")
	}
	return s, cut
}
