# Internals

Why the library is built the way it is. Nothing here is needed to use it -
this is for the curious, for reviewers, and for anyone building something
similar.

## How it works, and why it looks like this

- **The bundled `WebView2Loader.dll` is a bootstrapper, not the browser.** It is
  160 KB that locates the WebView2 runtime already installed on the machine,
  loads its client DLL and forwards to it; every browser feature comes from that
  runtime. The runtime itself is a full Chromium build of several hundred
  megabytes which Microsoft distributes rather than letting apps ship it: it is
  in-box on Windows 11, was rolled out to Windows 10 through Microsoft Edge, and
  updates itself through the Edge updater, not through this library. That is
  also why the loader's own version matters so little - it is version-agnostic
  by design and only skips runtimes below its minimum. Which features exist is
  decided per interface at `QueryInterface` time, so an older runtime does not
  fail to load; individual capabilities simply fall back, exactly as HUD
  transparency does when composition support is missing.
- **One browser for the whole game, almost always.** Every WebView2 environment
  starts its own browser process tree and wants its user-data folder to itself,
  so the library keeps a single environment and gives out as many overlay
  windows as mods ask for. There is one exception, forced by the browser: a
  browser that is hosting a transparent overlay refuses to create a windowed
  one (`ERROR_INVALID_STATE`), and environments sharing a user data folder
  share the browser. So when a mod opens a window while another mod's
  transparent overlay is up, that window gets a second browser of its own -
  about six processes and a quarter of a gigabyte, measured, which is why it is
  created only for that case and not up front. Pages in it have their own
  browser profile, so per-origin storage does not carry across (measured,
  row 253).
- **Its own thread.** WebView2 is COM and needs a thread that is STA and pumps
  messages. The game's main thread is neither, so the library runs one.
- **One command queue, drained by that thread, for every overlay of every
  mod.** A handle's `Show`, `Post`, `LoadHtml` and the rest are closures
  queued for the overlay thread; creations sit in a second queue so that a
  browser start, which pumps messages while it waits, never runs another
  creation from inside itself. Commands are drained *before* creations, which
  has a consequence every consumer meets on its first open: the `Show` and
  `LoadHtml` posted right after `Create` run before the window exists, so
  they defer - the window records what was asked and the creation tail
  applies it once the browser view is there (a command that lands while the
  creation is already waiting for its view defers the same way; a
  `SetBounds` does too since 1.12.0, where it used to be dropped). The queue
  is bounded in two tiers since 1.11.0: a share per overlay (1,024 waiting
  commands) under a ceiling for the whole queue (4,096). Fire-and-forget
  commands are refused past either bound - past the share with a warning
  naming the overlay and its mod, at most once a minute; past the ceiling
  with a queue-wide warning that names nobody - so a mod posting in a loop
  costs itself, not the mod next to it, which only waits behind the backlog
  until the whole queue is at its ceiling. Obligations - a `Dispose`, an
  answer owed to the page - are counted against the ceiling but never
  refused and never against a share, since their number is bounded by the
  calls that created them. 1.10.0 had the ceiling alone, and the first mod
  to fill it had every other mod's next command refused; the comment said
  otherwise, which is why this paragraph exists.
- **A handler holds that thread.** Under the default dispatch every event
  handler and every `OnRequest` handler of every overlay runs on the one thread
  that also drains the queue above, so a slow one delays the others rather than
  only itself: a handler that slept 800 ms made another overlay's round trip
  take about 660 ms instead of 50 (rows 258-260). The library does not time
  handlers, interrupt them or log a slow one; the dispatch modes and the deferred
  `OnRequest` exist so that the work can be somewhere else. A request's deadline
  is checked by a sweep that is itself a command on this queue, every 250 ms
  (row 262), and a page's own deadline is a timer in the page (row 261).
- **`Hide` is two switches, and neither stops the page.** The browser view is set
  invisible and the window is hidden. The hidden window alone makes the page report
  `hidden` and draw no frame (row 149, measured with the view's switch left
  out); the library does both. The page's scripts keep running, throttled by the browser to about one
  timer tick a second (row 243), so nothing the library does stops JavaScript -
  which is why parking a HUD with an empty shape, which leaves the page
  rendering (row 245), is a different trade and not a cheaper `Hide`.
- **Every callback-taking call settles exactly once.** Script results,
  request answers and visibility answers all follow one shape: a once-only
  call object held by the window, answered on every path that gives up on it
  - the completion, a failure, a close, and for script and request answers a
  retarget - and delivered through the handle's result path, which survives
  `Dispose` and goes quiet only during shutdown; a queue refusal is answered
  by the handle itself, before the window is involved. A visibility answer additionally has a
  precedence (`Disposed` over `Failed` over `RefusedFullscreen` over
  `Superseded` over the two normal outcomes) and one parking slot per window
  for the creation gap; a newer request settles the parked one as
  superseded, so at most one ever waits.
- **While the game quits, the overlay thread never makes a call that waits for
  the game's thread, and so it does not destroy its windows.** The windows are
  owned by the game window and live on the overlay thread, and an owner and its
  owned windows on different threads share one input state. Destroying (or
  hiding, or deactivating) the window that is the active one while a second
  window of the game still exists makes Windows send the game window the
  activation messages one after the other - `WM_WINDOWPOSCHANGING`,
  `WM_WINDOWPOSCHANGED`, `WM_ACTIVATEAPP`, `WM_NCACTIVATE`, `WM_ACTIVATE`,
  `WM_IME_SETCONTEXT`, `WM_IME_NOTIFY`, `WM_SETFOCUS` - and wait for each
  answer. In the quit the game's thread is inside its window procedure and
  answers none of them, so the overlay thread sat in `DestroyWindow` inside a
  `finally`; the runtime aborts background threads at exit, defers an abort
  inside a `finally`, cannot interrupt a native call and waits for the thread
  without a bound, so the process never ended (rows 327-339). The browser's
  `Controller.Close`, the release of the composition and DirectComposition
  objects, the dispatcher window and the keyboard hook do not wait (measured),
  so teardown keeps all of that and skips only the `DestroyWindow` of the
  overlay windows while `OverlayHost.Stopping` is set: Windows destroys the
  windows of an exiting thread itself, in a few milliseconds and without a
  word to the owner. The rule for new code: while stopping, nothing on the
  overlay thread may activate, focus, show, hide, destroy, re-parent or
  re-own a window, take or release a capture, send a message to a window of
  the game or move a window in z-order - gate it on `OverlayHost.Stopping`
  (`CloseFromHost`, `fail`, `applyShow`, `createCore`, the drag and mouse
  paths are the places that have it). Calls that only read, `PostMessage`, and
  `SetWindowPos` with `SWP_NOACTIVATE | SWP_NOZORDER` are fine (row 337). The
  host is meant to learn about the quit early, from `Application.quitting`,
  and also on the thread abort (a defensive line: the thread waits in
  `GetMessage`, which an abort may not wake, so it is not known to be
  reached); neither is proven outside the game. The plugin never pumps
  messages on Unity's thread to make this work, because that would run the
  game's window procedure again in the middle of its quit. What no code can
  close: a call that passed its `Stopping` test just before the quit arrived
  and is already waiting inside Windows. The early signal makes that rare. Also
  not measured: windows owned by an overlay window (DevTools, a file dialog)
  at the quit. Measured on CoreCLR with a window of a thread that ends
  without destroying it: Windows destroys it without entering its window
  procedure (no `WM_DESTROY`, no `WM_NCDESTROY`), so the managed thunk of the
  class procedure is not entered at the thread exit; this was not measured
  under Mono.
- **A HUD's cursor is the browser's own handle, set by the library, and never
  NULL.** In visual hosting the browser cannot set the cursor: it raises
  `CursorChanged`, and the library reads the handle (`get_Cursor`, slot 7) and
  sets it. The handle is the browser's and is alive when `CursorChanged` is
  delivered; the browser frees it when it delivers the next one, and can go on
  naming it for a while after that, which the header warns about ("the HCURSOR
  can be freed", so keep a copy if you do more than set it at once). The rule the
  code follows is that the cursor on screen is the one the browser last
  announced: the browser's own handle is set whenever it is alive (the copy is
  only for the case in which that handle cannot be shown). A freed handle is
  not a new announcement and so changes nothing: what is on screen stays, or
  the library's own copy of that image (`CopyIcon`, made when the handle was
  announced and alive) is shown if the handle is no longer on screen, or the
  arrow when there is no copy of it. A freed handle that comes with a system
  cursor id gets that system cursor, because the id is fresh. Nothing ever sets
  a NULL cursor. Liveness is told by `SetCursor` itself, which never replaces a
  live cursor with a dead one: for the handle that already is the thread's
  cursor it returns that handle when it is alive and NULL when it was destroyed
  (a cursor destroyed while it is current stays current, and on screen, until
  another replaces it, so `GetCursor() == handle` proves nothing); for any other
  handle it replaces the cursor when the handle is alive and fails, changing
  nothing, when it is not (rows 340-344). The cursor is also applied from
  `CursorChanged` itself while the pointer is on the window, or the window holds
  the mouse capture (row 375, `CC25`: under a capture the system asks nobody for
  a cursor, so the page's new cursor would otherwise wait for the release). The
  window knows that the pointer is on it from a private flag set by a mouse
  message with a point inside the client area while the window is visible, or by
  the system's own `WM_SETCURSOR` for the client area - which also arms
  `TrackMouseEvent`, so the flag does not outlive the pointer - and cleared by
  `WM_MOUSELEAVE`, a message with a point outside (a button released after a drag
  out of the window), click-through and `Hide`, because the cursor belongs to the
  input queue the game's window shares and the pointer may be over the game. So a
  pointer that rests gets the page's new cursor without waiting for a move. It
  is an overlay-thread call that waits for nobody: `SetCursor`, `GetCursor`,
  `CopyIcon` and `DestroyIcon` do not wait for the game's thread, which is what
  the quit rule above asks of everything the overlay thread does while the host
  is stopping (rows 371 and 372, `SOB14` and `SOB15`).
- **1.13.0 cleared the cursor to NULL, and that made the browser's fault worse.**
  1.13.0 told a freed handle from a live one by clearing the cursor to NULL
  first and setting the handle again, and it answered a freed handle with the
  arrow. The clear left the pointer without a cursor for single frames on a
  real display (`CCR1`, row 363: 170 samples of a 1 ms sampler in 150 s in the
  final run, 281 to 289 in earlier ones, 0 for the final build in every run),
  and the arrow replaced the image the page had asked for. With real clicks 1.13.0
  had 11 stuck episodes (below) in each of two runs of 150 s and showed the
  arrow for an image in 5,494 and 7,347 of 9,375 reads; the build without the
  clear and without the recovery had 4 and 1 episodes and the arrow for an image
  in 133 and 164 reads. So removing the clear made the fault rarer, not absent:
  with clicks it comes on every build measured, and that is why the recovery
  below exists. Under the real pointer without clicks it was not seen on the
  second machine, on 1.13.0 or on the final build (`CCR2`, row 364).
- **The browser's stuck state: it names a freed handle and announces nothing
  more.** Measured outside the game, on a VM with posted messages and on a
  second machine with a real pointer and real clicks (runtime 158.0.4370.61); the
  numbers are in rows 360-369 and 378-405, and the cause is not known.
  *Onset.* In the four onsets that were traced announcement by announcement
  (second machine, posted clicks; real clicks showed the same shape in the
  traces of the experiment build) a mouse button went up and, in the same 16 ms tick, the
  pointer moved from an image box to another cursor region (the plain page in all
  four). The browser then announced an image handle that was alive when the
  library copied it and already gone when the library selected it right after (a
  watcher thread found it gone at its first look, within about a millisecond).
  After that the browser announced nothing, although a move was posted every
  16 ms, and `get_Cursor` went on returning the freed handle. In every traced
  case the state ended with the next change of cursor region. *What the handle
  values show.* A cursor handle is a generation in the high word and a slot in the
  low word. The next cursor the browser created after a stuck state took the slot
  of the freed handle with the next generation (`0x4E41007D` then `0x4E42007D`;
  `0x2D6A02DB` then `0x2D6B02DB`), so it had created and freed nothing in
  between: in that state the browser holds no image cursor, it is on a cursor it
  did not announce. The page's own cursor at the place of the four onsets was the
  arrow. *A healthy browser names a freed handle too.* In 1.2% of the image
  announcements of two runs (48 of 4,167 and 55 of 4,139) the handle was already
  gone when the library selected it, and the next announcement followed within a
  millisecond. In 24 traced runs every freed name either ended within 1.0 ms
  (median 0.1 to 0.2 ms per run) or lasted more than 100 ms; nothing was seen
  in between. *Where the getters answer from.* `get_Cursor` and
  `get_SystemCursorId` answer from what the WebView2 client library holds in
  this process (median 0.10 us per call, 99th percentile 0.10 to 0.20 us, 4,000
  calls each on both machines, row 377, `CC12b`); they are not calls into the
  browser process. The image handle belongs to the browser process:
  `DestroyCursor` on it from the host returns FALSE with error 1435 and the
  handle stays alive (row 352, `CC12`), which is why rows `CC13` to `CC16` stage
  the freed handle with a stand-in.
- **What ends the stuck state, and what does not.** One mouse move sent to the
  browser at a point outside the page, followed at once by a move back to the
  pointer's position, ended it every time: 35 of 35 such pairs, each sent for a
  freed name that had lasted 100 ms or more (real clicks, second machine, a build
  of the experiment before the recovery was in the library), were followed by two
  announcements, the first 0.2 to 0.8 ms later (median 0.4 ms, the arrow for the
  outside point) and the second 0.7 to 1.5 ms after the pair (median 0.9 ms, the
  cursor of the position, with a live handle); and in every run of the final
  build no stuck episode was left. What does not end it: a leave alone (what the
  library sends for click-through; in a player's session the state survived a
  flyout being closed and opened again), the move outside while a button is held (the browser holds
  the capture), a move inside the same cursor region. What does not prevent it,
  each measured against the unchanged library and none of it in the library: an
  extra `WM_SETCURSOR` before each mouse message, an extra move after a release,
  answering `WM_SETCURSOR` without touching the cursor when nothing changed,
  dropping repeated moves, a `CursorChanged` handler that returns at once and
  works from a posted message (16 episodes in 2,400 real presses against 14 in
  2,526), selecting the arrow right after the library's part of the handler, and
  any order of the first steps of the handler. Do not try these again. One
  tendency, with its caveat: time spent in the handler after the library's part
  raised the number of episodes in the posted storm (150, 400 and 1,000 us and two
  extra `GetIconInfo` calls gave 3, 8, 4 and 9 episodes per 150 s in one run each,
  against 0 to 1 without), but the spread between runs is large (the same switch
  gave 90, 1, 0, 2 and 0 in five runs of another variant), so it is not a rate. A mod
  that hooks the cursor path should keep its part short. Rates: with real clicks,
  1.13.0 had 24 episodes in 2,779 fast presses and the final build with the
  option off 18 in 2,318; the posted clicks of the same page gave 1, 0 and 1
  episodes in about 2,570 presses per run, so a real press provokes it far more often
  per press. How often it begins in real use is not known: the probe presses far
  more often than a player and moves to another region in the tick of each
  release.
- **The recovery is a small state machine on the overlay thread (1.14.0,
  `OverlayOptions.RecoverStuckCursor`, on by default).** It acts only in an
  interactive HUD, the only place where the library sets the cursor for the
  browser. *The record.* `stuckHandle` is the freed handle the browser names,
  `stuckChanges` the `cursorChanges` count when it was first seen (so a newer
  announcement of the same handle is a new record), `stuckSince` the Stopwatch
  time of that first sight (0 for no record) and `stuckNudges` how many nudges
  this record has had. Every time the library answers for the cursor
  (`WM_SETCURSOR`, the apply from `CursorChanged`, and its own timer),
  `applyCursor` runs `showCursor`, which reports the freed handle it met (only a
  freed handle without a system id, answered by leaving it, by the copy or by the
  arrow), and then `noteFreedName`. No freed handle ends the record. A handle or
  an announcement count that differs from the record's starts a new one and arms
  the timer for 100 ms (`StuckPersistMilliseconds`). The same record seen again
  before 100 ms re-arms the timer for the rest; at 100 ms or more it calls
  `nudgeStuckCursor`. A record also ends with `Hide`, click-through, `Dispose` and
  a failed window (`clearStuckRecord`). `stuckLastNudge`, when the window's last
  nudge went, belongs to the window and survives all of that: the nudge itself
  makes the browser announce, which ends the record, so a spacing kept per record
  would let a browser that falls back after each recovery be nudged about every
  150 ms (row 385, `CC34`; the mutant with the spacing per record fails it). With
  the option off `noteFreedName` clears the record and returns, no timer is armed
  and nothing else of this runs: the cursor can then stay on the previous image
  until the page's cursor changes again. Row 395 (`CC39`) is the row that sees
  the whole chain (`showCursor` reports the name, `applyCursor` keeps the record,
  the first sight arms the timer, the timer nudges) without a chance onset: a
  stand-in for the browser's controller names a freed handle with system id 0, one
  `WM_SETCURSOR` is sent and then nothing, and the library's own timer must nudge
  once within 450 ms. Rows 398 and 399 (`CC42`, `CC43`) pin down that click-through
  and `Hide` end the record.
  *The timer.* One one-shot timer, `CursorTimerId = 2` (id 1 is the follow-the-game
  timer), with two uses. After every announced image (a handle and system id 0)
  while the pointer is over the visible window, it is armed for 50 ms
  (`RestCheckMilliseconds`): a resting pointer gets no `WM_SETCURSOR`, and
  nothing else would look at the handle that was just announced. And it carries
  the deadline of a record: the 100 ms of persistence, the rest of whatever is
  holding a nudge back, a re-ask every 100 ms while a button is down, and 500 ms
  after a nudge. There is one id and so one pending deadline: arming replaces it.
  The `WM_TIMER` case stops the timer first, returns when the window is closed or
  the host is stopping, and otherwise applies the cursor (when the pointer is
  over the visible window or the window holds the capture); that look arms again
  whatever is still due, so a deadline that was replaced is found again as long as
  the record lives. Row 401 (`CC45`) tells the 50 ms rest check from the 100 ms
  persistence timer: a stand-in announces an image that is alive through the
  library's own `CursorChanged` handler, the image is destroyed at once, no
  `WM_SETCURSOR` is sent, and the library must find the freed name by its own look
  and nudge once within 450 ms. Row 402 (`CC46`) pins down the one-shot: after an
  announced live image the library looks once more and then no more (the
  stand-in's getters are read equally often 250 ms and 650 ms after the
  announcement).
- **When a nudge is sent, in the order of the code, and why.**
  `nudgeStuckCursor` is the recovery itself: a mouse move to
  `client.right + 40, client.bottom + 40` (`NudgeMargin`, a point outside the
  page) and a move back to where the pointer is (the last position the page
  was sent while the window still has one, see point 4), with the modifier
  flags of the last message and no button flags. It returns without
  sending when:
  1. the option is off, the window is closed, hidden or without a controller,
     the host is stopping, or the pointer is not over the visible window (no
     retry: a pointer that returns brings a `WM_SETCURSOR` or an announcement);
  2. a mouse button is down that this window saw go down (the library's own
     count of presses, not the physical button; it is resynchronised by
     `WM_CAPTURECHANGED`). It asks again after 100 ms. Under the capture the move
     outside does not help (above), and it would disturb a drag;
  3. the record has already had three nudges (`StuckMaxNudges`), a cap per record
     and not per window (row 392, `CC36`, asks for the same freed name at 110, 620
     and 1130 ms after the first sight, which sends three nudges, and once more
     510 ms after the third, which sends nothing; a cap of four and no cap both
     fail it);
  4. a button went up less than 50 ms ago (`ButtonUpQuietMilliseconds`). The
     state begins about 22 ms after a release, when the pointer moves to another
     cursor region in that time. The quiet time is a precaution, not a tuned
     value. It was checked against the traces of two real-click runs of an
     experiment build that still cleared the cursor to NULL and nudged at 100 ms
     without a quiet time: 19 nudges were sent within 50 ms after a release (0.6
     to 16.4 ms after it; all 8 nudges of one run, 11 of the 23 of the other).
     18 of them ended the state. One, sent 14.8 ms after the release, got its two
     announcements, and 17.5 ms later (33 ms after the release, in the tick of the
     next press) the newly announced image was freed again with nothing
     announced; the next nudge, 166.8 ms after the first, ended it. So there is
     one supporting case in 19, in a build with the NULL clear. 50 ms is a bound
     above the 22 ms. It asks again for the rest of the 50 ms (a retry falling due
     inside the quiet time is treated the same);
  5. the window's last nudge, of any record, was less than 500 ms ago
     (`StuckRetryMilliseconds`). It asks again for the rest. 500 ms is a
     ceiling on how often a page can see the pair, chosen, not measured: at most
     two nudges a second per window is the bound that always holds, because a
     browser that falls back into the state after each recovery starts a new
     record each time (it did that only after a new click in the measurements).
  It then takes the position the page was last sent (`lastMouseX/Y`) if the
  window still has one (`haveMouse`) and it is inside the client area, otherwise
  `GetCursorPos` converted to the client area, and gives up if that is outside too. The record and the timer
  come before the two calls: the count, `stuckLastNudge`, `cursorNudges`, the
  retry timer for 500 ms (when fewer than three nudges have been sent) and the
  log line are set first, because the browser's announcements can be delivered
  inside the calls, on this thread, and run `applyCursor` again. The log line
  goes through `OverlayHost.LogDiagnostic`: "the browser has named a freed
  cursor for N ms; sending a mouse move outside the page and back (attempt k of
  3). The page sees a mouseleave and a mouseenter." The pointer bookkeeping
  (`pointerOver`, the last position and flags, the button count, the time of the
  last release) is in `forwardMouse`, which handles messages the system
  delivered, and not in `sendMouse`, the one call that hands a mouse event to the
  browser: the nudge's own two moves go through `sendMouse`, and the point outside
  must not become the position the next nudge returns to, nor make the window
  think the pointer has left. `Hide` and
  closing (`CloseFromHost`) end the record and kill the timer (closing kills it
  only while the host is not stopping, next bullet); click-through ends the record, and a timer
  that fires afterwards finds the pointer not over the window and does nothing.
  `Hide`, click-through and `WM_MOUSELEAVE` also forget the position (`haveMouse`
  is false until the next mouse move or button message the system delivers). The reason for
  `WM_MOUSELEAVE`: the page is told the pointer left, so the last position is no
  longer where the pointer is, and when the pointer comes back `WM_SETCURSOR`
  arrives before the first mouse move. A recovery that falls due at that moment
  used to send the page back to the place the pointer had left; now it asks the
  system where the pointer is (`GetCursorPos`) and sends nothing if that is not
  over the window. Row 404 (`CC48`) pins this down; the page's last `mousemove`
  shows it with a real pointer over the HUD, and the same build without the
  line fails it. A click-through switch sends the browser a leave, which does
  not end the state (above).
- **The recovery keeps the quit rule, accepts three trade-offs, and has names
  that must stay.** The quit rule above is about what the overlay thread may
  do while the host is stopping. The calls this adds are `SetTimer` and
  `KillTimer` on the thread's own window (neither waits for another thread), the
  browser's mouse input for the nudge, `GetClientRect`, `GetCursorPos` and
  `ScreenToClient`. None of them runs while stopping: `armCursorTimer` returns
  when the window is closed, without a handle, or `OverlayHost.Stopping`; the
  `WM_TIMER` case returns for closed or stopping before it looks at anything;
  `nudgeStuckCursor` checks `Stopping` first; `forwardMouse` returns at once
  while stopping, so the bookkeeping does not run; and closing skips its
  `KillTimer` while stopping, like it skips `DestroyWindow`. Rows 372 and 373
  (`SOB15`, `SOB16`) run the teardown with the library's own copy as the
  thread's cursor and with the capture held. The trade-offs: (1) A stuck state
  shows the wrong cursor (the previous image, or the arrow when there is no copy)
  for about 100 to 160 ms before the nudge: the longest wrong stretch of reads in
  the five final real-pointer runs with the recovery on was at most 160.3 ms
  (`CCR13`, row 390), and the longest freed run in the final real-pointer runs was
  112.2 to 112.6 ms, and 431.3 ms once. (The batch that confirmed the final
  library, three real-pointer runs with 2,659 presses, had no stuck episode;
  its longest freed runs were 191.9, 112.6 and 250.9 ms and its longest wrong
  stretches 128.1, 156.2 and 127.2 ms.) That 431 ms run
  (`n10` of row 388) is the spacing at work: a state that comes back within 500 ms
  of a nudge waits for the rest of the 500 ms. (2) No nudge while a button is
  held, so a state that begins under a held button lasts until the release, the
  quiet time of 50 ms and the next look of the 100 ms re-ask; with the pointer
  outside the window under the capture there is no nudge at all (the move outside
  would not help there either). (3) The cap of three is per record,
  not per window, and a record ends with every answer that is not the same freed
  name; what always bounds the page's cost is the spacing, at most two nudges a
  second per window. What the page sees per nudge is measured (`CC35b`, row 405):
  on the root element 1 `mouseleave`, 1 `mouseenter`, 1 `pointerleave` and 1
  `pointerenter`; on the element under the pointer 1 `mouseleave` and 1
  `mouseenter`; on the document 1 `mouseout` and 1 `mouseover`; 1 `mousemove` at the
  pointer's position and none for the point outside the page. The enter follows the
  leave about a millisecond later (0.4 to 1.2 ms in ten pairs, on the page's own
  clock). That is for mod authors in [API.md](API.md). Not measured: elements deeper
  in the hover chain than the root and the element under the pointer, whether a
  `:hover` style is visibly lost in between (whether a frame is drawn between the
  leave and the enter), CSS cursor keywords that the browser draws from its own
  bitmaps, and the game; the standard system cursors come with an id and are never
  affected, so a page that uses only those is not affected. The names: the private fields `currentCursor`,
  `cursorChanges` and `compositionController` keep their names and meaning,
  because consumers were promised that. The three counters the probe reads
  (`cursorFreedNames`, `cursorCopiesShown`, `cursorNudges`) are always kept. The probe's staged rows (`CC31` to `CC48` and `CC35b`, `SOB15`) also call
  `nudgeStuckCursor`, `noteFreedName`, `clearStuckRecord` and
  `releaseMouseForClickThrough`, and read or set `stuckLastNudge`, `lastButtonUp`,
  `cursorChanges`, `pointerOver`, `haveMouse`, `isVisible`, `compositionController`,
  `cursorChangedCallback` and `options` by name; renaming them breaks those rows,
  not consumers (a renamed counter makes the staged rows INCONCLUSIVE, not FAIL). Nothing of this has run in the game.
- **Owned popup windows, not child windows.** Unity presents through a
  flip-model swapchain, which does not composite child windows.
- **A frameless window moves under a capture of its own, not the system's
  move loop.** The page's `beginMove`/`beginResize` arrive as a request on
  a reserved channel after the press; the window checks the physical primary
  button is still down (a late message must not take the mouse for a gesture
  nobody is making), takes the mouse from the browser's child window with
  `SetCapture`, checks the button once more, and places itself from
  `GetCursorPos` against the start rectangle on every `WM_MOUSEMOVE` until
  the button comes up. The system's modal loop would have done the move, but
  a frameless window is a bare `WS_POPUP` with no sizing border for it to
  resize; one mechanism for both halves is one mechanism to prove. The end
  saves bounds exactly like `WM_EXITSIZEMOVE` does for a framed window - if
  the window moved at all - and answers the page's request with the outcome,
  bound to the asking document like every other answer. That answer is the
  page's only sign of the end: once the capture is ours, the browser tells
  the page nothing about the press (measured, row 110). One thing learnt on
  the way:
  Windows enforces a sizable window's minimum track size on `SetWindowPos`
  too, so a framed window gets `MinWidth`/`MinHeight` twice - which is why
  the row proving the library's own clamp uses a frameless one.
- **Hand-built COM vtables instead of Microsoft's managed wrapper.** The wrapper
  cannot be used under Unity's Mono: the SDK marks inherited vtable slots with
  `_VtblGap`, Mono ignores those markers, and native calls then land on the
  wrong function - measured, it kills the process with no managed exception.
  Function pointers taken from delegates work reliably, so every interface used
  here is bound by explicit slot number, taken from the official `WebView2.h`.
  Members of versioned interfaces (`ICoreWebView2Controller2` and later) are
  reached only via an explicit `QueryInterface` plus an absolute slot counted
  through every inherited member - and each such slot must be proven by an
  observable effect before it is trusted; see `WebOverlay/Interop/WebView2Api.cs`.
- **A HUD is composed, not drawn into its window.** The browser renders into a
  DirectComposition visual instead of a child window
  (`WS_EX_NOREDIRECTIONBITMAP`), which is what makes true per-pixel alpha and
  forwarded mouse input possible at all. One trap worth knowing if you build
  something similar: `WS_EX_TRANSPARENT` only takes a window out of hit-testing
  when `WS_EX_LAYERED` is set as well, so a display-only HUD carries both -
  learned from a release where it swallowed every click. The same holds for an
  interactive HUD, which is created without `WS_EX_LAYERED`: when it must let
  the mouse through at run time (`SetClickThrough`), the library adds both
  bits and takes both off again, because `WS_EX_TRANSPARENT` alone leaves it
  hit (measured, row 157). Those writes happen on the overlay thread; a style
  written from another thread sends messages to the window's own thread and
  waits for it.
- **The browser has a top-level window of its own under an interactive HUD.**
  For an interactive HUD the browser process creates a window of class
  `Chrome_WidgetWin_1`, title `about:blank`, at the HUD's rectangle, layered
  but not transparent, with `WS_EX_TOOLWINDOW` and `WS_EX_NOACTIVATE` and no
  owner. It sits at the bottom of the window order, below every application
  window and just above the desktop. The library does not create it or move
  it. It matters for a click through a click-through HUD: when the library
  knows a game window the HUD is owned by it and the click finds that window
  (measured with a stand-in window, row 411); only where
  no other window lies under the HUD does the click find the browser's window
  (rows 411 and 412). Measured on runtime 158.0.4370.61; other versions, and
  whether the browser ever raises it, were not measured.
- **The chroma key is what older systems fall back to.** DWM applies
  `LWA_COLORKEY` to a window's classic redirection surface, which Chromium's
  GPU compositing bypasses - so keying the page's own pixels does not work
  (measured). What does work: `DefaultBackgroundColor` alpha 0 makes the
  browser render nothing where the page paints nothing, those pixels show the
  window's key-color background brush, and the chroma key replaces exactly
  them with the game. Hit-testing reads the same surface, which is why such a
  HUD is click-through everywhere and cannot be selective.

- **A certificate the library accepts is accepted for the browser, not for
  the overlay.** `AcceptCertificates` answers the browser's
  `ServerCertificateErrorDetected` with "always allow", and the browser keeps
  that answer for the host and the certificate for its whole session - across
  overlays, past the overlay's own disposal, and across ports - and never asks
  again, so a later overlay's pin is not consulted for a certificate already
  accepted - by any overlay of any mod, on any port of the host (rows
  220-226). The handler decides synchronously, from the request
  URI and the SHA-256 of the DER bytes inside the certificate's PEM text, and
  answers "cancel" itself only for a listed authority with the wrong
  certificate; for everything else it leaves the default, so the option
  changes nothing it was not asked to. The pure part - parsing, matching,
  hashing - is `CertificateRules`, without COM, so what a mistake could turn
  into a hole reads in one file.

One caution: WebView2 transparency has regressed before in runtime updates
(opaque instead of transparent, runtime 145.x, fixed since). If a HUD suddenly
shows a dark background after a Windows update, suspect the runtime first.

## The proof behind it

[`tools/Probe`](../tools/Probe) is a host that drives the built DLL outside
the game. It is the proof behind every hand-bound vtable slot in this library
and the source of every row in [FAULT-TESTS.md](FAULT-TESTS.md); it ships in
no release. A slot number read off a header is a guess until something observable
changes because of it. `tools/Audit-SoftDependency.ps1` is the same idea
pointed at consumers: the soft-dependency rules are mechanical, so the build
enforces them.

## Review history

The library was reviewed repeatedly during development - code reviews,
regression reviews per release, and two outside first-contact assessments.
Those reports are dated snapshots of the commits named in their headers and
live outside the repository; what came of them is recorded where it belongs:
fixes in [CHANGELOG.md](../CHANGELOG.md), measurements in
[FAULT-TESTS.md](FAULT-TESTS.md). The `CONSUMER-API-WISHLIST` pair in this
folder is the one piece of that history kept here, because its answers
explain several API decisions. None of these files describes the
current state. What is true now lives in three places: this
documentation, [FAULT-TESTS.md](FAULT-TESTS.md) for what is measured, and
[CHANGELOG.md](../CHANGELOG.md) for how it got here.
