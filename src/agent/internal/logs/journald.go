package logs

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"os/exec"
	"strconv"
	"strings"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// JournalKey is the checkpoint key of the journald source.
const JournalKey = "journald"

// JournalSource follows the systemd journal through `journalctl --output=json
// --follow`. Shelling out keeps the agent a static binary without cgo and
// libsystemd; journalctl ships with every systemd host.
type JournalSource struct {
	Binary     string   // default "journalctl"
	Units      []string // only these units (all when empty)
	StartAtEnd bool     // without a checkpoint, start with new entries only
	Cursor     string   // from the checkpoint
	Out        chan<- []Entry
	Log        *slog.Logger
	Now        func() time.Time
	// Directory makes journalctl read journal files from a directory (tests, containers).
	Directory string
}

// Run follows the journal until ctx ends, restarting journalctl when it exits.
func (j *JournalSource) Run(ctx context.Context) {
	if j.Binary == "" {
		j.Binary = "journalctl"
	}
	if j.Now == nil {
		j.Now = time.Now
	}
	if j.Cursor == "" && j.StartAtEnd {
		// Pin "the end" to a cursor now and report it as the position, so entries
		// written while the agent restarts (or before its first record) are not
		// skipped by a later start at the end.
		if c, err := j.latestCursor(ctx); err != nil {
			j.Log.Warn("could not read the journal position; starting with new entries", "error", err)
		} else {
			j.Cursor, j.StartAtEnd = c, false
			if c != "" {
				select {
				case j.Out <- []Entry{{Key: JournalKey, Pos: Checkpoint{Cursor: c}}}:
				case <-ctx.Done():
					return
				}
			}
		}
	}
	delay := time.Second
	for ctx.Err() == nil {
		started := j.Now()
		err := j.follow(ctx)
		if ctx.Err() != nil {
			return
		}
		if j.Now().Sub(started) > time.Minute {
			delay = time.Second
		}
		level := slog.LevelWarn
		if errors.Is(err, exec.ErrNotFound) {
			level = slog.LevelError
		}
		j.Log.Log(ctx, level, "journal reader stopped; restarting", "error", err, "retry_in", delay)
		select {
		case <-ctx.Done():
			return
		case <-time.After(delay):
		}
		delay = min(delay*2, time.Minute)
	}
}

// Args returns the journalctl arguments for the current position.
func (j *JournalSource) Args() []string {
	args := []string{"--output=json", "--follow", "--all", "--no-pager", "--quiet"}
	if j.Directory != "" {
		args = append(args, "--directory="+j.Directory)
	}
	switch {
	case j.Cursor != "":
		args = append(args, "--after-cursor="+j.Cursor)
	case j.StartAtEnd:
		args = append(args, "--lines=0")
	default:
		args = append(args, "--no-tail")
	}
	for _, u := range j.Units {
		args = append(args, "--unit="+u)
	}
	return args
}

// latestCursor returns the cursor of the newest journal entry, or "" for an
// empty journal (then reading from the start skips nothing).
func (j *JournalSource) latestCursor(ctx context.Context) (string, error) {
	args := []string{"--output=json", "--lines=1", "--all", "--no-pager", "--quiet"}
	if j.Directory != "" {
		args = append(args, "--directory="+j.Directory)
	}
	ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	out, err := exec.CommandContext(ctx, j.Binary, args...).Output()
	if err != nil {
		return "", err
	}
	lines := strings.Split(strings.TrimSpace(string(out)), "\n")
	if lines[0] == "" {
		return "", nil
	}
	var e struct {
		Cursor string `json:"__CURSOR"`
	}
	if err := json.Unmarshal([]byte(lines[len(lines)-1]), &e); err != nil || e.Cursor == "" {
		return "", fmt.Errorf("unexpected journalctl output: %.200q", lines[len(lines)-1])
	}
	return e.Cursor, nil
}

func (j *JournalSource) follow(ctx context.Context) error {
	cmd := exec.CommandContext(ctx, j.Binary, j.Args()...)
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	var stderr strings.Builder
	cmd.Stderr = &limitedWriter{w: &stderr, n: 4096}
	if err := cmd.Start(); err != nil {
		return err
	}
	j.Log.Info("following the systemd journal", "units", j.Units, "resume", j.Cursor != "")
	r := bufio.NewReaderSize(stdout, 1<<20)
	for {
		line, err := r.ReadBytes('\n')
		if len(line) > 0 {
			if e, ok := ParseJournalEntry(line, j.Now()); ok {
				j.Cursor = e.Pos.Cursor
				select {
				case j.Out <- []Entry{e}:
				case <-ctx.Done():
					_ = cmd.Wait()
					return ctx.Err()
				}
			}
		}
		if err != nil {
			werr := cmd.Wait()
			if errors.Is(err, io.EOF) && werr != nil {
				return errors.New(strings.TrimSpace(werr.Error() + ": " + stderr.String()))
			}
			if stderr.Len() > 0 {
				return errors.New(strings.TrimSpace(stderr.String()))
			}
			return err
		}
	}
}

type limitedWriter struct {
	w io.Writer
	n int
}

func (l *limitedWriter) Write(p []byte) (int, error) {
	if l.n > 0 {
		k := min(len(p), l.n)
		_, _ = l.w.Write(p[:k])
		l.n -= k
	}
	return len(p), nil
}

// journald priorities (syslog levels) to OpenTelemetry severity.
var priorities = []struct {
	num  int32
	text string
}{
	{SevFatal + 3, "EMERG"}, {SevFatal + 2, "ALERT"}, {SevFatal, "CRIT"}, {SevError, "ERR"},
	{SevWarn, "WARNING"}, {SevInfo2, "NOTICE"}, {SevInfo, "INFO"}, {SevDebug, "DEBUG"},
}

// ParseJournalEntry converts one line of `journalctl --output=json`.
func ParseJournalEntry(line []byte, now time.Time) (Entry, bool) {
	var m map[string]json.RawMessage
	if err := json.Unmarshal(line, &m); err != nil {
		return Entry{}, false
	}
	str := func(k string) string {
		raw, ok := m[k]
		if !ok {
			return ""
		}
		var s string
		if json.Unmarshal(raw, &s) == nil {
			return s
		}
		// Non-UTF-8 fields come as arrays of byte values.
		var b []byte
		var ints []int
		if json.Unmarshal(raw, &ints) == nil {
			for _, v := range ints {
				b = append(b, byte(v))
			}
			s, _ := CleanBody(b)
			return s
		}
		return ""
	}
	cursor := str("__CURSOR")
	if cursor == "" {
		return Entry{}, false
	}
	ts := now
	if us, err := strconv.ParseInt(str("__REALTIME_TIMESTAMP"), 10, 64); err == nil && us > 0 {
		ts = time.UnixMicro(us)
	}
	body, cut := CleanBody([]byte(str("MESSAGE")))
	sev, sevText := int32(0), ""
	if p, err := strconv.Atoi(str("PRIORITY")); err == nil && p >= 0 && p < len(priorities) {
		sev, sevText = priorities[p].num, priorities[p].text
	}
	unit := str("_SYSTEMD_UNIT")
	ident := str("SYSLOG_IDENTIFIER")
	service := ident
	if service == "" {
		service = strings.TrimSuffix(unit, ".service")
	}
	if service == "" {
		service = str("_COMM")
	}
	if service == "" {
		service = "journald"
	}
	attrs := []metrics.Attr{{Key: "hostlight.log.source", Value: "journald"}}
	for _, kv := range [][2]string{
		{"systemd.unit", unit}, {"syslog.identifier", ident}, {"process.pid", str("_PID")},
		{"process.command", str("_COMM")}, {"journald.transport", str("_TRANSPORT")},
	} {
		if kv[1] != "" {
			attrs = append(attrs, metrics.Attr{Key: kv[0], Value: kv[1]})
		}
	}
	if cut {
		attrs = append(attrs, metrics.Attr{Key: "hostlight.truncated", Value: "true"})
	}
	return Entry{
		Rec: &Record{Time: ts, Observed: now, Body: body, SevNum: sev, SevText: sevText, Service: service, Attrs: attrs},
		Key: JournalKey, Pos: Checkpoint{Cursor: cursor},
	}, true
}
