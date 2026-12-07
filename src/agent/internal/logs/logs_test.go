package logs

import (
	"context"
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
	"time"

	logspb "go.opentelemetry.io/proto/otlp/logs/v1"

	"github.com/somama12/hostlight/src/agent/internal/export"
	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

var quiet = slog.New(slog.NewTextHandler(io.Discard, nil))

func TestDetectSeverity(t *testing.T) {
	cases := map[string]int32{
		`2026-12-06 10:00:00 ERROR something broke`:       SevError,
		`level=warn msg="disk slow"`:                      SevWarn,
		`{"time":"x","level":"debug","msg":"hi"}`:         SevDebug,
		`[info] started`:                                  SevInfo,
		`Dec  6 10:00:00 host kernel: [CRIT] overheating`: SevFatal,
		`plain text with error in lower case`:             0,
		`WARNING: deprecated`:                             SevWarn,
		`{"severity":"NOTICE","message":"ok"}`:            SevInfo2,
		`GET /api/errors 200` + strings.Repeat(" x", 200): 0,
	}
	for line, want := range cases {
		if got, _ := DetectSeverity(line); got != want {
			t.Errorf("DetectSeverity(%q) = %d, want %d", line, got, want)
		}
	}
}

func TestParseTimestamp(t *testing.T) {
	loc := time.FixedZone("X", 3600)
	now := time.Date(2026, 12, 6, 12, 0, 0, 0, loc)
	cases := []struct {
		line string
		want time.Time
		ok   bool
	}{
		{"2026-12-06T10:30:00.123Z GET /", time.Date(2026, 12, 6, 10, 30, 0, 123e6, time.UTC), true},
		{"2026-12-06T10:30:00+0200 x", time.Date(2026, 12, 6, 8, 30, 0, 0, time.UTC), true},
		{"[2026-12-06 11:15:01,500] INFO x", time.Date(2026, 12, 6, 11, 15, 1, 5e8, loc), true},
		{"Dec  6 11:59:00 host sshd[1]: x", time.Date(2026, 12, 6, 11, 59, 0, 0, loc), true},
		{"2020-01-01T00:00:00Z ancient", time.Time{}, false},
		{"no time here", time.Time{}, false},
	}
	for _, c := range cases {
		got, ok := ParseTimestamp(c.line, now)
		if ok != c.ok || (ok && !got.Equal(c.want)) {
			t.Errorf("ParseTimestamp(%q) = %v %v, want %v %v", c.line, got, ok, c.want, c.ok)
		}
	}
	// A December line read in January belongs to last year.
	jan := time.Date(2027, 1, 1, 0, 5, 0, 0, loc)
	if got, ok := ParseTimestamp("Dec 31 23:59:00 x", jan); !ok || got.Year() != 2026 {
		t.Errorf("year rollover: %v %v", got, ok)
	}
}

func TestCleanBody(t *testing.T) {
	s, cut := CleanBody([]byte{'a', 0xff, 'b'})
	if s != "a�b" || cut {
		t.Errorf("got %q %v", s, cut)
	}
	s, cut = CleanBody([]byte(strings.Repeat("x", MaxRecordBytes+5)))
	if len(s) != MaxRecordBytes || !cut {
		t.Errorf("not cut: %d %v", len(s), cut)
	}
}

// --- file source ---

type clock struct{ t time.Time }

func (c *clock) now() time.Time      { return c.t }
func (c *clock) add(d time.Duration) { c.t = c.t.Add(d) }
func appendFile(t *testing.T, p, s string) {
	t.Helper()
	f, err := os.OpenFile(p, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := f.WriteString(s); err != nil {
		t.Fatal(err)
	}
	f.Close()
}

type harness struct {
	t   *testing.T
	src *FileSource
	out chan []Entry
	clk *clock
	pos map[string]Checkpoint
}

func newHarness(t *testing.T, cfgs []FileConfig, initial map[string]Checkpoint) *harness {
	out := make(chan []Entry, 1000)
	clk := &clock{t: time.Now()}
	h := &harness{t: t, out: out, clk: clk, pos: map[string]Checkpoint{}}
	h.src = &FileSource{Configs: cfgs, Initial: initial, Out: out, Log: quiet, Now: clk.now}
	h.src.start()
	t.Cleanup(h.src.close)
	return h
}

// poll runs one poll and returns the bodies read; positions accumulate in h.pos.
func (h *harness) poll() []string {
	h.t.Helper()
	if !h.src.poll(context.Background()) {
		h.t.Fatal("poll stopped")
	}
	var bodies []string
	for {
		select {
		case es := <-h.out:
			for _, e := range es {
				if e.Rec != nil {
					bodies = append(bodies, e.Rec.Body)
				}
				if e.Pos.Deleted {
					delete(h.pos, e.Key)
				} else if e.Key != "" {
					h.pos[e.Key] = e.Pos
				}
			}
		default:
			return bodies
		}
	}
}

func eq(t *testing.T, got []string, want ...string) {
	t.Helper()
	if strings.Join(got, "|") != strings.Join(want, "|") {
		t.Fatalf("got %q, want %q", got, want)
	}
}

func TestFileStartsAtEndThenFollowsAndNewFilesStartAtBeginning(t *testing.T) {
	dir := t.TempDir()
	a := filepath.Join(dir, "a.log")
	appendFile(t, a, "old 1\nold 2\n")
	h := newHarness(t, []FileConfig{{Paths: []string{filepath.Join(dir, "*.log")}, StartAtEnd: true}}, nil)
	eq(t, h.poll())
	appendFile(t, a, "new 1\n\nnew 2\r\n")
	eq(t, h.poll(), "new 1", "new 2")
	b := filepath.Join(dir, "b.log")
	appendFile(t, b, "b 1\n")
	eq(t, h.poll(), "b 1")
	if got := h.src.tailers[fileKeyOf(t, b)].service; got != "b" {
		t.Errorf("service = %q", got)
	}
}

func fileKeyOf(t *testing.T, p string) string {
	fi, err := os.Stat(p)
	if err != nil {
		t.Fatal(err)
	}
	return fileKey(fileID(fi))
}

func TestRotationByRenameLosesAndRepeatsNothing(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "app.log")
	appendFile(t, p, "")
	h := newHarness(t, []FileConfig{{Paths: []string{p}, StartAtEnd: true}}, nil)
	eq(t, h.poll())
	appendFile(t, p, "1\n2\n")
	eq(t, h.poll(), "1", "2")
	// The writer appends to the old file after rename, then the new file appears.
	appendFile(t, p, "3\n")
	if err := os.Rename(p, p+".1"); err != nil {
		t.Fatal(err)
	}
	appendFile(t, p+".1", "4\n")
	appendFile(t, p, "5\n")
	got := h.poll()
	eq(t, got, "3", "4", "5")
	appendFile(t, p+".1", "6\n")
	eq(t, h.poll(), "6")
	h.clk.add(rotatedGrace + time.Second)
	eq(t, h.poll())
	if len(h.src.tailers) != 1 {
		t.Fatalf("rotated file still open: %d tailers", len(h.src.tailers))
	}
	if len(h.pos) != 1 {
		t.Fatalf("rotated file still checkpointed: %v", h.pos)
	}
}

func TestCopyTruncateStartsOver(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "app.log")
	appendFile(t, p, "")
	h := newHarness(t, []FileConfig{{Paths: []string{p}}}, nil)
	appendFile(t, p, "aaaa 1\naaaa 2\n")
	eq(t, h.poll(), "aaaa 1", "aaaa 2")
	if err := os.Truncate(p, 0); err != nil {
		t.Fatal(err)
	}
	appendFile(t, p, "b\n")
	eq(t, h.poll(), "b")
	// Truncated and refilled past the old offset between two polls: the first bytes changed.
	if err := os.Truncate(p, 0); err != nil {
		t.Fatal(err)
	}
	appendFile(t, p, "cccccccccccc 1\ncccccc 2\n")
	eq(t, h.poll(), "cccccccccccc 1", "cccccc 2")
}

func TestRestartResumesFromCheckpointAndDetectsInodeReuse(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "app.log")
	appendFile(t, p, "")
	h := newHarness(t, []FileConfig{{Paths: []string{p}}}, nil)
	appendFile(t, p, "one\ntwo\n")
	eq(t, h.poll(), "one", "two")
	h.src.close()

	appendFile(t, p, "three\n")
	h2 := newHarness(t, []FileConfig{{Paths: []string{p}, StartAtEnd: true}}, h.pos)
	eq(t, h2.poll(), "three")
	h2.src.close()

	// Same inode, different content (deleted and recreated): the fingerprint no longer
	// matches, so the file is read from the start instead of from the stale offset.
	cp := h2.pos[fileKeyOf(t, p)]
	if err := os.WriteFile(p, []byte("fresh content line\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	h3 := newHarness(t, []FileConfig{{Paths: []string{p}, StartAtEnd: true}}, map[string]Checkpoint{fileKeyOf(t, p): cp})
	eq(t, h3.poll(), "fresh content line")
}

func TestFileRotatedWhileStoppedIsFinished(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "app.log")
	appendFile(t, p, "")
	h := newHarness(t, []FileConfig{{Paths: []string{p}}}, nil)
	appendFile(t, p, "before stop\n")
	eq(t, h.poll(), "before stop")
	h.src.close()

	appendFile(t, p, "written while stopped\n")
	if err := os.Rename(p, p+".1"); err != nil {
		t.Fatal(err)
	}
	appendFile(t, p, "new file\n")
	h2 := newHarness(t, []FileConfig{{Paths: []string{p}, StartAtEnd: true}}, h.pos)
	got := h2.poll()
	eq(t, got, "written while stopped", "new file")
}

func TestLongLinesPartialLinesAndMultiline(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "app.log")
	appendFile(t, p, "")
	h := newHarness(t, []FileConfig{{Paths: []string{p}}}, nil)
	appendFile(t, p, strings.Repeat("x", MaxRecordBytes+100)+"\nshort\nno newline yet")
	got := h.poll()
	if len(got) != 2 || len(got[0]) != MaxRecordBytes || got[1] != "short" {
		t.Fatalf("long line: %d records", len(got))
	}
	eq(t, h.poll())
	h.clk.add(PartialLineWait)
	eq(t, h.poll(), "no newline yet")

	q := filepath.Join(dir, "java.log")
	appendFile(t, q, "")
	h2 := newHarness(t, []FileConfig{{Paths: []string{q}, MultilineStart: regexp.MustCompile(`^\d{4}-`)}}, nil)
	appendFile(t, q, "2026-12-06 ERROR boom\n\tat a.B(C.java:1)\n\tat d.E(F.java:2)\n2026-12-06 INFO next\n")
	eq(t, h2.poll(), "2026-12-06 ERROR boom\n\tat a.B(C.java:1)\n\tat d.E(F.java:2)")
	// The checkpoint stops before the open record, so a restart reads it again.
	if off := h2.pos[fileKeyOf(t, q)].Offset; off != int64(len("2026-12-06 ERROR boom\n\tat a.B(C.java:1)\n\tat d.E(F.java:2)\n")) {
		t.Fatalf("offset %d", off)
	}
	h2.clk.add(PartialLineWait)
	eq(t, h2.poll(), "2026-12-06 INFO next")
}

func TestExcludesAndCompressedFiles(t *testing.T) {
	dir := t.TempDir()
	for _, n := range []string{"a.log", "a.log.1.gz", "debug.log"} {
		appendFile(t, filepath.Join(dir, n), "x\n")
	}
	h := newHarness(t, []FileConfig{{Paths: []string{filepath.Join(dir, "*")}, Exclude: []string{"debug.*"}}}, nil)
	h.poll()
	if len(h.src.tailers) != 1 {
		t.Fatalf("tailers: %d", len(h.src.tailers))
	}
}

// --- spool, pipeline, journald ---

func TestSpoolPersistsBatchesAndPositionsAndBlocksWhenFull(t *testing.T) {
	dir := t.TempDir()
	sp, pending, err := OpenSpool(dir, 2<<20)
	if err != nil || len(pending) != 0 {
		t.Fatal(err, pending)
	}
	pos := map[string]Checkpoint{"k": {Offset: 42}}
	if err := sp.Write(context.Background(), export.Batch{ID: "b1", Body: []byte("body1"), Points: 3}, pos); err != nil {
		t.Fatal(err)
	}
	if err := sp.Write(context.Background(), export.Batch{ID: "b2", Body: make([]byte, 1<<20)}, nil); err != nil {
		t.Fatal(err)
	}
	// Full: the next write waits until a batch is removed.
	ctx, cancel := context.WithTimeout(context.Background(), 50*time.Millisecond)
	defer cancel()
	if err := sp.Write(ctx, export.Batch{ID: "b3", Body: make([]byte, 1<<20)}, nil); err == nil {
		t.Fatal("write into a full spool did not block")
	}

	sp2, pending, err := OpenSpool(dir, 1<<20)
	if err != nil {
		t.Fatal(err)
	}
	if len(pending) != 1 || pending[0]["k"].Offset != 42 {
		t.Fatalf("positions not recovered: %v", pending)
	}
	b, ok := sp2.Peek()
	if !ok || b.ID != "b1" || string(b.Body) != "body1" || b.Points != 3 {
		t.Fatalf("peek: %+v", b)
	}
	sp2.Remove("b1")
	if b, _ := sp2.Peek(); b.ID != "b2" || sp2.Len() != 1 {
		t.Fatalf("after remove: %s %d", b.ID, sp2.Len())
	}
}

func TestPipelineSpoolsRecordsWithTheirPositions(t *testing.T) {
	dir := t.TempDir()
	sp, _, _ := OpenSpool(filepath.Join(dir, "spool"), 1<<30)
	cps, _ := LoadCheckpoints(filepath.Join(dir, "cp.json"))
	res := func() []metrics.Attr {
		return []metrics.Attr{{Key: "service.name", Value: "hostlight-agent"}, {Key: "host.name", Value: "h"}}
	}
	p := NewPipeline(sp, cps, res, "1", quiet)
	done := make(chan struct{})
	go func() { p.Run(context.Background()); close(done) }()
	now := time.Now()
	p.In <- []Entry{
		{Rec: &Record{Time: now, Observed: now, Body: "a", Service: "nginx", SevNum: SevInfo}, Key: "f1", Pos: Checkpoint{Offset: 2}},
		{Rec: &Record{Time: now, Observed: now, Body: "b", Service: "api"}, Key: "f2", Pos: Checkpoint{Offset: 5}},
		{Key: "f1", Pos: Checkpoint{Offset: 3}},
	}
	close(p.In)
	<-done
	b, ok := sp.Peek()
	if !ok || b.Points != 2 {
		t.Fatalf("no batch: %+v", b)
	}
	data := decode(t, b.Body)
	if len(data.ResourceLogs) != 2 || attr(data.ResourceLogs[0].Resource.Attributes, "service.name") != "api" ||
		attr(data.ResourceLogs[1].Resource.Attributes, "host.name") != "h" {
		t.Fatalf("resources: %v", data.ResourceLogs)
	}
	saved, _ := LoadCheckpoints(filepath.Join(dir, "cp.json"))
	if s := saved.Snapshot(); s["f1"].Offset != 3 || s["f2"].Offset != 5 {
		t.Fatalf("checkpoints: %v", s)
	}
}

func TestParseJournalEntry(t *testing.T) {
	line := `{"__CURSOR":"s=abc;i=1","__REALTIME_TIMESTAMP":"1796536800123456","PRIORITY":"3","MESSAGE":"Failed to start x","_SYSTEMD_UNIT":"nginx.service","SYSLOG_IDENTIFIER":"nginx","_PID":"42"}`
	e, ok := ParseJournalEntry([]byte(line), time.Now())
	if !ok || e.Key != JournalKey || e.Pos.Cursor != "s=abc;i=1" {
		t.Fatalf("%+v", e)
	}
	r := e.Rec
	if r.Body != "Failed to start x" || r.SevNum != SevError || r.SevText != "ERR" || r.Service != "nginx" ||
		r.Time.UnixMicro() != 1796536800123456 || attrOf(r.Attrs, "systemd.unit") != "nginx.service" {
		t.Fatalf("%+v", r)
	}
	bin, ok := ParseJournalEntry([]byte(`{"__CURSOR":"c","MESSAGE":[104,105,255],"_COMM":"bash"}`), time.Now())
	if !ok || bin.Rec.Body != "hi�" || bin.Rec.Service != "bash" || bin.Rec.SevNum != 0 {
		t.Fatalf("%+v", bin.Rec)
	}
	if _, ok := ParseJournalEntry([]byte(`not json`), time.Now()); ok {
		t.Fatal("parsed garbage")
	}
}

func TestJournalSourceResumesAfterCursorAndRestartsTheReader(t *testing.T) {
	dir := t.TempDir()
	argsFile := filepath.Join(dir, "args")
	script := filepath.Join(dir, "journalctl")
	// A fake journalctl: records its arguments, prints two entries, then exits.
	body := fmt.Sprintf(`#!/bin/sh
echo "$@" >> %s
echo '{"__CURSOR":"c1","MESSAGE":"first","PRIORITY":"6"}'
echo '{"__CURSOR":"c2","MESSAGE":"second","PRIORITY":"4"}'
`, argsFile)
	if err := os.WriteFile(script, []byte(body), 0o700); err != nil {
		t.Fatal(err)
	}
	out := make(chan []Entry, 10)
	ctx, cancel := context.WithCancel(context.Background())
	j := &JournalSource{Binary: script, Units: []string{"nginx.service"}, Cursor: "c0", Out: out, Log: quiet}
	go j.Run(ctx)
	var got []string
	for len(got) < 3 {
		select {
		case es := <-out:
			got = append(got, es[0].Rec.Body)
		case <-time.After(5 * time.Second):
			t.Fatal("timeout")
		}
	}
	cancel()
	eq(t, got, "first", "second", "first")
	args, _ := os.ReadFile(argsFile)
	lines := strings.Split(strings.TrimSpace(string(args)), "\n")
	if !strings.Contains(lines[0], "--after-cursor=c0") || !strings.Contains(lines[0], "--unit=nginx.service") || !strings.Contains(lines[1], "--after-cursor=c2") {
		t.Fatalf("args: %q", lines)
	}
}

func decode(t *testing.T, gz []byte) *logspb.LogsData {
	t.Helper()
	d, err := unmarshalGzip(gz)
	if err != nil {
		t.Fatal(err)
	}
	return d
}

func attrOf(attrs []metrics.Attr, k string) string {
	for _, a := range attrs {
		if a.Key == k {
			return a.Value
		}
	}
	return ""
}

func TestJournalSourcePinsTheEndToACursorOnFirstStart(t *testing.T) {
	dir := t.TempDir()
	argsFile := filepath.Join(dir, "args")
	script := filepath.Join(dir, "journalctl")
	// The position lookup (--lines=1) returns the newest entry; following prints one new entry.
	body := fmt.Sprintf(`#!/bin/sh
echo "$@" >> %s
case "$*" in
*--lines=1*) echo '{"__CURSOR":"tail","MESSAGE":"old","PRIORITY":"6"}' ;;
*) echo '{"__CURSOR":"c1","MESSAGE":"new","PRIORITY":"6"}'; sleep 5 ;;
esac
`, argsFile)
	if err := os.WriteFile(script, []byte(body), 0o700); err != nil {
		t.Fatal(err)
	}
	out := make(chan []Entry, 10)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	j := &JournalSource{Binary: script, StartAtEnd: true, Out: out, Log: quiet}
	go j.Run(ctx)
	var got []Entry
	for len(got) < 2 {
		select {
		case es := <-out:
			got = append(got, es...)
		case <-time.After(5 * time.Second):
			t.Fatal("timeout")
		}
	}
	if got[0].Rec != nil || got[0].Pos.Cursor != "tail" {
		t.Fatalf("first entry should report the pinned position: %+v", got[0])
	}
	if got[1].Rec == nil || got[1].Rec.Body != "new" {
		t.Fatalf("second entry: %+v", got[1])
	}
	args, _ := os.ReadFile(argsFile)
	lines := strings.Split(strings.TrimSpace(string(args)), "\n")
	if !strings.Contains(lines[1], "--after-cursor=tail") || strings.Contains(lines[1], "--lines=0") {
		t.Fatalf("args: %q", lines)
	}
}

func TestRotatedFilesAreReadFirst(t *testing.T) {
	s := &FileSource{tailers: map[string]*tailer{
		"file:1:10": {},
		"file:1:2":  {gone: true},
		"file:1:30": {},
		"file:1:99": {gone: true},
	}}
	eq(t, s.keys(), "file:1:2", "file:1:99", "file:1:10", "file:1:30")
}
