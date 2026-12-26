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
  messages. On SPT 4.1 the game's main thread is neither; on SPT 5.0 it is STA
  (measured), and the library runs a thread of its own there all the same (see
  [Two builds from one set of sources](#two-builds-from-one-set-of-sources)).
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
- **What was sent before a retarget goes, what was sent after it stays.**
  `targetEpoch` counts up with every accepted `Navigate` or `LoadHtml` that
  names the first target or another one than the target already named, and never
  goes back; every outbox entry and retained value carries the epoch it was
  accepted in. Naming the page that is already the target again replaces
  nothing. The call only marks (`forgetBefore`): the page is left when the
  browser really starts going, and the origin filter can still refuse after the
  browser has taken the request. At the top-level `NavigationStarting` of the
  mod's navigation the entries of an earlier epoch go, and a script or a
  question of the mod dropped there is answered null. Answers to page questions
  are exempt, because the document generation decides about them. A call that
  is not a retarget leaves the mark alone, a rejected call puts the earlier mark
  back, and the epoch never goes back. A call made before the browser exists
  sets the mark too, and the start of the first navigation acts on it, so what
  was sent for a page that the mod replaced during start-up does not reach the
  page that loads. What was sent before any page was named is the exception: the
  first call that names a page sets `unaimedBelow` to the new epoch, entries
  below it are spared, whichever page the mod names in the end, and it goes to
  0 when a navigation of the mod's starts. A question of the mod is buffered
  with generation 0, so it follows the target like a plain send, also across a
  reload of the same page. By its code, in 1.15.0 the start of the new page
  dropped everything buffered and retained, what was sent after the call
  included, and a question was bound to the document showing when it was asked.
- **A value for the new page does not take an old one's place.** An entry is
  being left (`isBeingLeft`) when its epoch is below `forgetBefore` and not
  below `unaimedBelow`. While that holds, `remember` does not put a new value
  into the slot of a retained value of the same channel: it removes the old one
  and appends the new one, so the page named receives its values in the order
  they were set after the call. `buffer` looks for a waiting `LatestOnly` send of
  the same channel from the end of the outbox and stops at an entry that is being
  left. The test is against the mark and not against `targetEpoch`, because a
  refused call raises the epoch for good without any page being left.
- **After a refusal by the filter, the page that stays gets what waited.** When
  the refused navigation was the mod's own retarget and the page is ready and
  loaded, the retained values set since the refused call are sent to it and the
  outbox is flushed (after a refused call that was not a retarget, the outbox
  alone). Not after a top-level `about:srcdoc`, with or without a fragment: the
  browser replaces the page all the same there (rows 297 and 321), so what was
  handed over would be lost instead of staying buffered. By its code, in 1.15.0
  what waited there stayed until a later load. Before the outbox is served,
  `keepNewestOfLatestOnly` leaves one send per `LatestOnly` channel, the newest:
  a send from before the refused call and one from after it can both be waiting.
  A page that stays without being the mod's target gets the answers it asked for
  and nothing else (`serveDocumentElsewhere`, below).
- **What happened while the refused call was pending is noted.** Two things can
  happen while the mod's start is owed and be needed when its call is then
  refused.
  - The page that stays finishes loading. That completion is not taken, because
    a start is owed, and no other comes. The completion handler notes its
    identity in `skippedCompletionId` when the completion is successful and
    names both the navigation adopted last and the document showing. The
    refusal asks for exactly that identity on both, and then marks the page
    ready; a page that is the target gets replay, flush and `PageLoaded`, any
    other goes through `serveDocumentElsewhere`. The origin is not enough for
    this: after a page of the mod that did not load, the earlier document is
    still showing, it can have the same origin, and what waits for that page is
    not for it. The note ends when `expectStart` sends another call to the
    browser, when another navigation is adopted, in `settleOnShownDocument`,
    and when a refusal has read it. The fallback to an earlier target (below)
    and the hand-over of an overdue page (`handOverOverdueTarget`; read from
    the code, no probe row) keep it across their own `expectStart`.
  - A navigation of the page's own is over without a new document: the filter
    refuses a redirect of it, or it ends without a document (next bullet; the
    browser was seen to end it when the mod named another address). The page it
    left from is not restored then, because the page the mod named is waited
    for. The identity goes to `skippedKeepId`, with `skippedKeepEnded` telling
    the second case from the first, only when it is the one of the navigation
    that the loaded page started (`pageBeforeNavigation`), so that another
    refused start cannot take its place. When the mod's call is refused as
    well, `keepPageAfterRefusedRedirect` restores the page without delivering,
    and the refusal delivers what waits; that page stays loaded, with no second
    `PageLoaded`. The adoption of another navigation ends the note;
    `settleOnShownDocument` applies it first and then ends it.
- **A navigation of the page's own that ends without a new document leaves the
  page as the page.** Before a failed completion is reported as "the page did
  not load", two tests are made. `leftPageStanding`: the navigation that ended
  is the one adopted last, the page started it from a page that had finished
  loading (`pageBeforeNavigation`), and the document showing is still the one
  that record names, so the browser reported no document for the navigation.
  `endedWithoutDocument`: the completion carries web error status 9
  ("connection aborted"). With both, `keepPageAfterRefusedRedirect` restores
  the navigation identity, the first generation, `pageReady` and `pageLoaded`,
  as after a refused redirect, and delivers what waited: first the values
  retained since that navigation started (`RetainedValue.Order` above
  `PageBeforeNavigation.RetainOrder`), which were only remembered while the
  page was not ready, then the outbox. That delivery of retained values applies
  after a refused redirect too. No `PageLoaded` is raised and no "the page did
  not load" warning is written; the navigation itself gets only a diagnostic
  line (a download that is blocked still logs its own warning). The cases run
  are an answer
  204, an answer that is an attachment and a navigation the page stops
  (rows 535-537 of [FAULT-TESTS.md](FAULT-TESTS.md)). By its code, up to
  1.15.0 the overlay wrote "the page did not load" with the mod's address for
  such a navigation and stayed not loaded, with its page on screen and every
  send buffered, until the next navigation; one run against the library built
  from `bdce308` showed that.

  What this relies on: the overlay tells "the page stays" from "the browser's
  error page took its place" by two things the browser reported in every run.
  The error page is reported as a document before the failed completion of its
  navigation, and a navigation that ended without a document carried web error
  status 9 while the one that ended on the error page carried 0. (The browser's
  second try of that address, about a second later, carried 9; by then nothing
  is recorded for the page before.) The first makes `leftPageStanding` false
  for the error page. The second is a further test, for a build of the browser
  that would report its error page only after the completion; that order was
  not seen. A navigation that ends without a document with another status is
  reported as a page that did not load; none was seen.
- **A navigation of the mod's owes its start.** `handOverTarget` gives the page
  to the browser and calls `expectStart`, which sets `awaitingNavigationStart`
  and notes the time (for an address with a fragment, `watchForSilentMove` then
  arms the one-shot timer, because the browser may answer such an address
  without a start); `startIsOwed` says whether the flag is set and younger
  than `StartGraceMilliseconds` (5 s). The start the wait is for is any
  top-level one, with two exceptions: while markup is expected, a start for
  another kind of address, and a start that carries the identity of the
  navigation adopted before the mod's call (`redirectOfAdopted`). The second is
  a redirect of an older navigation; the mod's own gets a new identity. A start
  the page made itself while the mod's own is owed takes the document
  generation and leaves the wait and the marks alone.
- **A newer page waits behind an owed start.** A call made while a start is owed
  is only recorded (`queueTarget`): `targetQueued` is set, `earlierTarget` keeps
  the target of the navigation in flight, the mark moves as for any retarget and
  a one-shot window timer (`QueueTimerId`) is armed for the end of the grace.
  The browser is not given the page yet, because two navigations handed over
  back to back could leave the overlay with no page, or call the wrong document
  the target. When the owed start arrives, `handOverQueuedTarget` hands the page
  named last to the browser from inside the `NavigationStarting` handler,
  cancels the arriving start and keeps waiting, now for the new navigation. It
  notes the cancelled navigation in `replacedNavigationId`, and that completion
  is dropped with a diagnostic line. So of several calls that wait behind one
  start only the last one's page becomes a document, and `PageLoaded` is raised
  once. When the browser rejects the newer page at once, the navigation in
  flight is the target again and goes on. When the page named last is the one
  that navigation loads anyway (A, B, A: `queuedIsEarlierTarget`, or the
  address of the arriving start), nothing is handed over: handing an address
  over again from inside its own start ended with no page at all in the
  `quick-targets` mode of the probe.
- **An overdue start does not hold a page back.** When the grace runs out with a
  page still queued, `handOverOverdueTarget` hands it to the browser and writes
  one warning; `Navigate` and `LoadHtml` call it first when they find that state
  before the timer has fired. When the page that waited only moves inside the
  document showing (`movesInsideDocument`), the address goes to the browser,
  the warning says that the mod has named the document that is showing since,
  and `settleOnShownDocument` ends the wait. When the browser rejects the page there, the
  target and the overdue wait are as before. It hands nothing over in a failed
  overlay, and the timer is not armed while the game quits. With nothing queued,
  a call made after the grace goes to the browser at once.
- **A refusal of the newer page falls back to the earlier one.** After a
  hand-over at a start or on an overdue wait, `haveEarlierTarget` is set. When
  the filter then refuses the newer page at its start, the earlier call's page
  is the target again and is handed to the browser again, with a diagnostic
  line, so the refused call falls back to the call before it and not to the page
  shown before both. Starting it again keeps the note of a skipped completion
  (`skippedCompletionId`), so that with two refused calls in a row while the
  page finishes loading, the refusal of the restarted call still finds it
  (`quick-targets` Q373 to Q378). A queued page that is loaded after the renderer ended
  (`startPendingNavigation`) falls back the same way.
- **The document on screen is recorded from the browser's own reports.**
  `ContentLoading` (`add_ContentLoading`, slot 9 of the browser control's
  interface) names the navigation whose document takes the place of the old
  one, and is not raised for a move inside a document: it sets
  `shownNavigationId` and `haveShownDocument` and clears
  `shownDocumentComplete`. The browser's own error page is not recorded as a
  document. `NavigationCompleted`, before any of its early returns, sets
  `shownDocumentComplete` for the document showing, and `activeNavigationOver`
  when the navigation adopted last has ended; a completion that failed for the
  document showing makes it unknown, and so does a renderer that ended.
  `SourceChanged` (`add_SourceChanged`, slot 11) is the report of a move inside
  a document. The record is kept apart from `pageReady` and `pageLoaded`, which
  say what the mod may assume of its target and which a call takes away before
  anything on screen has changed. As with the navigation and process events, an
  overlay whose registration of either event fails does not go live.
- **Three questions are asked of the record.** `navigationInFlight`: a
  navigation was adopted, has not ended, and its document is not the one
  showing. `shownDocumentStays`: the document is known and no such navigation
  is in flight; it may still be loading. `showsEarlierDocument`: the navigation
  adopted last is over and the document showing is not its own, as after a page
  that did not load, a redirect of it that the filter refused, or a navigation
  that ended without a document and was not taken for one that leaves its page.
- **A move inside the document is not waited for.** The browser raises no
  `NavigationStarting` for a `Navigate` that only adds or changes the fragment of
  the address showing (the `quick-targets` mode of the probe saw none), so a
  wait armed for it does not end. `movesInsideDocument` says yes for an `http` or
  `https` address with a fragment that equals the browser's current source up to
  the fragment, while `shownDocumentStays`. `Navigate` then hands the address
  over without `expectStart`. While the document is the page named before the
  call, nothing else changes: a loaded page keeps its state, with no new
  document and no `PageLoaded`, and sends go on; a page still loading reports
  its completion, which raises `PageLoaded` and delivers what waits. Otherwise
  the call names a new page, and `Navigate` has one route for that: it moves the
  mark (`forgetBefore`) and calls `settleOnShownDocument`. That is the case when
  a start is overdue, when the document was not the mod's target before the
  call, and when the overlay is not reporting the page loaded and the
  navigation adopted last is over without this document
  (`showsEarlierDocument`; the origin alone does not tell this case, the
  navigation the document came from does), as after a page of the mod that did
  not load. A navigation of the page's own that ended without a document is no
  such reason, because the page is reported loaded again after it. What is left
  of the page's own navigations, read from the code and not run: one it started
  while it was itself still loading, the second of two when the browser reports
  its start before the end of the first (not seen), and one that ended without a
  document with another status than 9. By its code, up
  to 1.15.0 such a call armed the wait, and the overlay had no loaded page until
  its next real navigation.
- **While the document may still be replaced, the browser's reports decide.**
  With another navigation in flight, or with no recorded document,
  `movesInsideDocument` says no and the address goes to the browser like any
  other, with a start expected. In five runs of the `quick-targets` mode, with
  the other navigation started by the mod on the same origin, by the mod on a
  second origin, or by the page, the browser ended that navigation (web error
  status 9, 1 to 6 ms after the call), raised no start, and moved inside the
  document 4 to 15 ms after the call. For the identical address that was already
  showing it ended the navigation and reported nothing else.
  `reconcileSilentMove` settles such a call: a start is owed for an address with
  a fragment, nothing is queued, `shownDocumentStays`, and the browser's source
  is exactly that address. It then calls `settleOnShownDocument`. It has three
  callers: `SourceChanged` without a new document, a `NavigationCompleted` that
  arrives while the start is owed, and the one-shot timer once the grace has
  run out. The first two write a diagnostic line, "the browser moved inside the
  document that is showing for the page the mod named; ..."; the timer writes a
  warning, and that path was only constructed in the probe. `PageLoaded` is
  raised once. What was sent before the call is dropped where the address
  differs from the one the mod named before, because only then is the call a
  retarget.
- **`settleOnShownDocument` ends a wait on the document showing.** It clears
  the wait and `expectInlineNavigation`, applies a noted keep
  (`skippedKeepId`, without delivering), so that the navigation identity and the
  first generation of the page that stays come back and an answer to a question
  it asked before its navigation is delivered, ends the notes above, drops what
  is below the mark, and takes readiness from the record (`shownDocumentStays`
  and `shownDocumentComplete`). A complete document is the loaded page, and its
  navigation becomes the one the bookkeeping goes by
  (`activeNavigationId = shownNavigationId`, over): then replay, flush,
  `PageLoaded`, from inside the call when `Navigate` is the caller. Without that
  step, after a page of the mod that did not load, the failed navigation stayed
  the one adopted last, a later navigation of the page's own was recorded
  against it and `leftPageStanding` did not hold for it (found by review, read
  from the code). A late completion of the failed navigation is now dropped as
  superseded. For a document that is still loading it adopts `shownNavigationId` as the active
  navigation, so that the completion is taken and not dropped as superseded.
- **Away and back before the first start.** The mod names another page and then,
  before the browser has reported that start, an address inside the document
  that is still showing. When the start arrives, `handOverQueuedTarget` hands
  the address to the browser, cancels the arriving start and calls
  `settleOnShownDocument`: what was sent before the last call is dropped, what
  was sent since is delivered, and `PageLoaded` is raised once when the
  document is complete, because the first call had taken `IsPageLoaded` away.
  An overdue wait ends through the same method, after a warning when the page
  had been queued.
- **An answer is tied to what asked.** A request of the mod is completed only by
  an answer that names the channel it was asked on; on another channel it stays
  open for the right answer or its deadline. The null answer to a page question
  on a reserved channel is bound to the document that asked, like every answer
  to a page, because the next document numbers its questions from 1 again.
  `PostMessageToPage` checks that binding (a generation other than 0) on the
  direct path, where the page is ready, as the outbox flush does: an answer
  whose document is not the one showing is not posted. It concerns that null
  answer and the answer to a page's drag request. The check is silent: the
  document that asked is gone, and its promise with it. No probe row covers it.
  The page shim keeps its `on` and `onRequest` tables without a prototype, so a
  channel named `toString` or `constructor` finds nothing until the page
  registers it. All of this is new against 1.15.0: there, by its code, the two
  answers, posted to a ready page, went to whatever document was showing.
- **An answer also reaches a document that is not the target.** The test "is the
  document showing the mod's target" in `PostMessageToPage` applies only to
  sends bound to no document (generation 0). The reply of an `OnRequest` handler
  and a refused move or resize therefore reach the document that asked, also
  after a redirect or a link took the page to another allowed origin. For the
  move and the resize this is read from the code; no probe row covers it. When a
  load ends on such a document, or it stays after a refused call or a refused
  redirect, `serveDocumentElsewhere` posts the buffered answers of that document
  (`deliverAnswersToAsker`), drops what else waits in the outbox with the warning
  "dropped N buffered send(s); ...", and answers the waiting script callbacks
  and requests of the mod with null. Such a document gets no `Post`, retained
  value, `ExecuteScript` or `PageLoaded`. The consequence: a document on any
  origin the mod allowed can call the mod's request handlers and read what they
  return.
- **A failure settles what waits.** Besides the running scripts, `fail()`
  answers the open requests with null and clears the outbox, which answers the
  buffered scripts, before the window is hidden and `Failed` is raised: no load
  will flush the outbox any more. On a failed or closed window a request is
  answered null at once (`refuseAfterFailure`), not at its deadline. A load
  that merely failed keeps its outbox. By its code, in 1.15.0 the open requests
  waited for their deadlines and buffered scripts for the close.
- **Disposing and quitting are asked at the moment of delivery.** An `OnRequest`
  handler that has not started when the handle is disposed is not called; the
  reply is null and reaches the page only while the window is still open. A
  handler or callback that was queued before the quit and is pumped or drained
  after it is not run, because `Stopping` is asked there again. Both checks are
  new against 1.15.0.
- **Addresses in log lines are cut down.** Logs get passed around, and an
  address can hold a password, a token or a whole document. `LogAddress.Of`
  (`WebOverlay/LogAddress.cs`), used by both engines, reduces what a log line
  shows of one. It is not complete; what is known and left is listed below. Its
  principle: where a text can be read in two ways, the reading that prints
  less is taken. In the order of the code:
  - Null stays null. Blanks at both ends go, and tabs and line breaks are
    removed anywhere in the text: the browser drops them before it reads an
    address, and a line break has no place in a log line.
  - A `data:` address prints as `a data: address`. An `about:` address is
    printed whole.
  - A file is recognised in three spellings: a `file:` address, a share path
    (two leading separators of either kind, `\\`, `//` or mixed) and a drive
    path (a character, a colon and a separator). Only the last part of its path
    is printed, after `file:`: the folders above it name the user, and a share
    names a computer. In a `file:` address the path ends at a query or a
    fragment, and `%2F` and `%5C`, in either case, count as separators, however
    often the percent sign is itself encoded (`%255C`): an escaping function
    writes a whole path that way. Every other character stays as written. A `#`
    that comes before any `?` and has a separator, encoded or not, anywhere
    behind it gives `file:` alone: a Windows path put behind `file:///` as it
    is may hold `#` in a folder name, and then neither part is surely a file
    name. In a drive or share path `#` is a character of a name, and a `?`
    starts a query, because no file name holds `?`; the text is cut there before
    the last part is looked for.
  - Two leading separators name a computer first, and so do four or more; three
    are the root of this computer. A share that names only a computer gives
    `file:` alone, and so does a path that ends in a separator.
  - The device prefixes `\\?\` and `\\.\`, also written with forward slashes,
    only say how the rest is to be read. They are skipped, with doubled
    separators behind them and `UNC\` after that. If what follows is not a
    drive path, its first part is a computer or a device, and a text of that
    one part gives `file:` alone. Behind `file:` only `\\.\` is read this way:
    there the `?` of the other starts a query, and the result is `file:` alone.
  - Everything else needs a scheme before its first colon (a letter, then
    letters, digits, `+`, `-` or `.`), and the runtime has to read the text as
    an absolute address (`Uri.TryCreate`). Otherwise it is
    `an unreadable address`.
  - A `blob:` address shows the address behind one prefix by the same rules;
    when a second `blob:` prefix follows it is `a blob: address`.
  - Only for `http`, `https`, `ws`, `wss` and `ftp` is a backslash read as a
    slash, as the browser does. For any other scheme a backslash may stand
    inside a user name, so the host part ends only at `/`, `?` or `#`.
  - Without `//` after the scheme, the address is named by its scheme
    (`a javascript: address`) only for `javascript`, `mailto`, `tel`, `sms`,
    `urn`, `view-source`, `filesystem` and the five web schemes. With any other
    it is `an unreadable address`, because `name:secret@host` and
    `computer:8080` have a user name or a computer in the place of the scheme.
  - With `//`, scheme, host, port and path are shown in the spelling given,
    without user name, password and fragment, and with a query as `?...`. Some
    shapes are `an unreadable address` instead, because the writer may have
    meant user information where the browser reads a host or a path. The host
    part ends at a backslash (`http://DOMAIN\NAME:PASSWORD@host/`). An `@`
    stands anywhere behind a host part that has user information of its own or
    ends in a colon (`http://NAME:#PASSWORD@host/`,
    `https://NAME:P@ss/w0rd@host/x`), because a password may hold the character
    that ended the host part; the price is that the correct address
    `https://user:pw@host/a/@scope/x` is not shown either. What stands behind
    the host's last colon is not digits (`news://NAME:pa/ssword@host`), so it
    is taken as the start of a password; a `]` counts as the end of an IPv6
    host only when the host opens with `[`.
  - The result is cut at 200 characters and `...`.

  The original string is cut, not rebuilt, so the spelling stays the writer's.
  Only printed text is affected: comparisons, certificate keys and origin
  checks take the address as it is. New against 1.15.0, which printed most of
  these whole or only cut their length. Error texts of the browser and page
  diagnostics do not go through it.

  Known and left:
  - An `about:` address is printed whole up to the length limit, fragment
    included, and a page chooses that text. The path of a web address and the
    last part of a file path are printed whatever they hold, so a secret in a
    path segment is printed. The scheme of an address with `//` is printed as
    written.
  - User information is what the browser reads as user information. With no
    `@` in the host part, and digits behind its colon or no colon at all, the
    text is printed as the browser reads it. Measured with the final code:
    `http://MARKU:2024#MARKP@nas.example/` gave `http://MARKU:2024`,
    `http://MARKU:2024?MARKP@nas.example/` gave `http://MARKU:2024?...`,
    `http://MARKU#MARKP@nas.example/` gave `http://MARKU`, and
    `http://MARKU:12/34@nas.example` came out whole. A user name is printed
    there, and in the last a password of digits.
  - `https://CORP/name:pw@host` is read as host and path and printed whole.
  - A one-letter scheme followed by `:/` is read as a drive path. A text that
    starts with two separators is always a share path.
  - In a `file:` address only the separators are decoded: an encoded `#` or
    `?`, and a device prefix whose `?` or `.` is itself encoded, are not read
    through, so behind such a prefix a computer name can be printed.
  - A page addressed as `file:///.../index.html#/route` prints `file:` alone.
    `localhost:8080/page.html` and addresses such as `magnet:` are
    `an unreadable address`.
  - The runtime's answer to `Uri.TryCreate` may differ for odd text between the
    three runtimes the library runs on: the game's Mono for the 4.1 build, .NET
    9 in the probe and .NET 10 for the 5.0 build. Where a runtime says no, the
    result is `an unreadable address`; where it says yes, the formatter's own
    string code cuts the text. For the 119 inputs of the test table the answer
    made no difference in the runs below.

  What was run. The inputs live in
  [`tools/Probe/LogFormatCases.cs`](../tools/Probe/LogFormatCases.cs), one file
  compiled into the probe and both test plugins: 119 inputs with their expected
  text in the rows LF1 to LF5, and 31 more in LF6 that are judged by length, by
  exception and by the marker `MARK`, which stands for the secret parts.
  - The probe's mode `log-format` calls the formatter by reflection outside the
    game, on .NET 9 with the 4.1 library, with no overlay, browser or navigation
    (rows 465-471 of [FAULT-TESTS.md](FAULT-TESTS.md)). With the final code it
    ran once alone and once inside the fifth full pass.
  - The entry `Format check` of the test plugin calls the formatter of the
    loaded library on the runtime the game runs on. It ran once in the SPT 4.1
    game and once in the SPT 5.0 game, with these last lines:
    `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=Mono 4.0.30319.42000`
    and
    `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=10.0.16`.
    Text outside the table was not run on the game's Mono. A rule that the
    runtime answers first on .NET 9 has no input there that fails without it:
    the backslash as the end of a web host part, and the web schemes in the
    list of schemes named without `//`.
  - Scripts outside the probe called the formatter of the 5.0 library by
    reflection on .NET 10.0.15. The final code was given 105 inputs, once. Four
    outputs held a marker, the four `http://MARKU...` lines above. As
    counterproofs, once each, earlier builds of the working tree, never
    released, were given single inputs:

    | input | an earlier build printed | the final code prints |
    |---|---|---|
    | `C:\pages\page.html?token=a/MARKQ` | `file:MARKQ` | `file:page.html` |
    | `//MARKSERVER/MARKFOLDER/page.html?at=12:00` | `a //MARKSERVER/MARKFOLDER/page.html?at=12: address` | `file:page.html` |
    | `\\?\UNC\MARKSERVER` | `file:MARKSERVER` | `file:` |
    | `file:///C:%255CUsers%255CMARKUSER%255Cpage.html` | `file:C:%255CUsers%255CMARKUSER%255Cpage.html` | `file:page.html` |
    | `MARKUSER:MARKP@nas.example` | `a MARKUSER: address` | `an unreadable address` |
    | `file:///C:/Users/MARKUSER#1/page.html` | `file:MARKUSER` | `file:` |
    | `http://MARKU:/MARKP@nas.example` | `http://MARKU:/MARKP@nas.example` | `an unreadable address` |
    | `https://user:P@MARKss/MARKw0rd@example.com/x` | `https://MARKss/MARKw0rd@example.com/x` | `an unreadable address` |
    | `news://MARKU:pa/MARKP@nas.example` | `news://MARKU:pa/MARKP@nas.example` | `an unreadable address` |

    Older counterproofs: the tenth session's 5.0 build gave `file:MARK` and
    `file:a` for two drive paths with a `#`, and the eleventh session's build
    printed the folders for one encoded address, the folder name for another,
    the computer name for the four-slash form that names only a computer and the
    query after a drive path (row 468 of [FAULT-TESTS.md](FAULT-TESTS.md)).
- **Known limits of this bookkeeping.**
  - A request of the mod that is dropped without entering the outbox (the page
    showing is not the target, or the outbox is full) is answered null at its
    deadline, in both engines. One made while the page is loading and still
    waiting when the load ends elsewhere is answered null then.
  - Three calls in a row whose newest the filter refuses: the page of the
    navigation in flight is the target again and also receives what was sent for
    the page named in between, which was not loaded.
  - A channel set before any page was named and set again after one was named
    counts as that page's. A retarget before the first page has started drops it
    with that page, and the earlier value is not brought back.
  - A start overdue by more than 5 s no longer holds a newer page back, so two
    navigations can then be in the browser at once, as up to 1.15.0.
  - A navigation the page starts itself in the moment of the mod's call can be
    taken for the mod's own. In that race one "the page did not load" warning
    was seen in the probe, and the page then loaded.
  - With the current code, a wait that runs out its grace was only constructed
    in the probe, by reflection on the window's own fields and methods. In the
    probe's runs the browser's reports of a silent move came within 15 ms.
  - A refused call of the mod made while a navigation of the mod's own has
    started and not shown its document: the browser ends that navigation, the
    target that is restored is not loaded, and the only line in the log is the
    one for the blocked navigation; the mod names the page again. Seen in five
    runs of `quick-targets` with a navigation of the mod's own; rows Q361 to
    Q363 state it. When the navigation under way is one the page started, the
    browser ends it as well and the page stays loaded (Q352 to Q360), and the
    refusal posts the values retained since the page's navigation started
    together with those retained since the call (`deliverAfterRefusal` with the
    order that `keepPageAfterRefusedRedirect` returns; Q357a).
  - A question the page asked before it started a navigation of its own that
    then did not replace the document: the document generation moves at the
    start of a navigation and comes back when the page is restored. The answer
    was delivered when the navigation ended without a document and when the
    mod's fragment call settled on the page (`quick-targets` Q364 to Q372, two
    runs). Where the page is not restored (the cases left above), the question
    gets no answer and ends at its deadline (read from the code).
  - The page starts a second navigation while its first is pending and has
    shown no document. Measured in four runs of `quick-targets` (Q379 to Q383),
    with a held first address and a second one, on the same origin, set 300 ms
    later by the page's script: the browser reported the failed completion of
    the first, with web error status 9 and no document for it, about 5 ms before
    the start of the second. The page was kept at the end of the first and was
    reported loaded for a few milliseconds, until the second started. The plain
    send made while the first was pending went to it, the page that was
    showing, and not to the document the second brought; the retained value
    reached both. `PageLoaded` was raised once, for the second, and no warning
    was written. Other ways of starting the second were not measured. Should the
    browser report the two the other way round, the end of the first would be
    dropped as superseded, nothing would be recorded for the second, and a
    second one that ends without a document would be reported as a page that
    did not load (read from the code).
  - A start that never comes, a refused later call and a page kept after a
    navigation of its own: the kept page then also gets a value the mod
    retained for the page whose start never came, because the refusal posts by
    the order of the kept page. The plain sends of that route go to the kept
    page as well. Read from the code; a start that never comes was only
    constructed in the probe.
  - A renderer that ends during a navigation of the page's own: the order of
    the failed completion and the report of the ended process was not measured.
  - A document whose completion failed after it was shown, the browser's error
    page and the page of a renderer that ended are not in the record. A
    `Navigate` with a fragment there goes to the browser as a navigation, and
    the overlay waits for its start.
  - Should the browser let a started navigation go on and show its document
    although the mod then named a fragment of the old one, the overlay waits for
    a start that does not come. No run of the probe saw this, and it is not
    handled.
  - A send made just before a fragment call that goes to the browser while
    another navigation is in flight is dropped, where the address is a new one.
    The same call on a loaded page with nothing in flight drops nothing.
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
  reached). The order of the quit signals was logged in the game on a
  second machine, by the library's test plugin, in 49 session logs (45 in the
  main menu, 4 in a raid): in every one of them `Application.wantsToQuit`,
  `OnApplicationQuit`, `Application.quitting`, `OnDisable` and `OnDestroy`
  came in this order, in one frame, on the main thread. In the main menu
  `OnApplicationQuit` came 3 to 17 ms after `Application.wantsToQuit`. The
  test plugin's own `Application.quitting` line came 18 to 43 ms after
  `OnApplicationQuit` in the 26 sessions of builds without a wait; over all
  main-menu sessions `OnDisable` and `OnDestroy` followed 410 to 555 ms and
  416 to 562 ms after that line. The library's handler for
  `Application.quitting` ran before the test plugin's in every session that
  has the library's quit line; the order follows the order of subscription
  and is not guaranteed for other mods.
  What the logs show about the main thread in between: no focus callback in
  the seven sessions in which the first stage of the wait below sufficed,
  and none before the second stage began in the sessions that needed it;
  that is a statement about what was logged, not about the engine. The
  library does not use `wantsToQuit` or `OnApplicationQuit`: the first only
  asks and a later handler can still say no, and a library that stopped for
  a quit that did not happen would stay stopped. The account with all
  counts is [What was measured in the running
  game](#what-was-measured-in-the-running-game).
- **A consumer that disposes before `Application.quitting` is covered by a
  bounded wait.** `Dispose()` while the host is not yet stopping destroys the
  window at once. If that window is the active one and a second window of the
  game exists, the overlay thread sits in `DestroyWindow` waiting for the
  game's thread, which no longer dispatches, and the stopping rule above
  comes too late for it. This happens with a consumer that disposes in
  `OnApplicationQuit`, or one that runs `Dispose()` and `Application.Quit()`
  in one frame (an exit button of a page), and it also happened with 1.13.0
  (the game hung in 3 of 3 test sessions of that kind).
  So `stop()` ends with `OverlayHost.WaitForEndAtQuit()`, after
  `OverlayHost.Shutdown()` (which still does not wait). It waits for the
  overlay thread to end, in two stages and with a bound of 2000 ms in all:
  stage 1 (250 ms) only waits with `Thread.Join` (the 5.0 build looks at
  `Thread.IsAlive` and sleeps instead, in this and in the next stage, see
  [Two builds from one set of sources](#two-builds-from-one-set-of-sources)),
  because a healthy teardown
  is over by then (5 to 18 ms in the 7 game sessions in which it was, 20 to
  55 ms at the desk, 104 ms cold) and in those 7 sessions no focus callback
  was logged during the quit, which is what a call into the game's window
  procedure would show; stage 2, only when the thread is still alive, posts
  the wake-up again and loops on
  `PeekMessage(PM_NOREMOVE | PM_QS_SENDMESSAGE)`, `Join(0)` and
  `MsgWaitForMultipleObjectsEx(QS_SENDMESSAGE)`. That peek delivers
  every message other threads SENT to the game's thread, which is what the
  blocked overlay thread needs, and removes and dispatches no posted message.
  The library does not use `GetQueueStatus(QS_SENDMESSAGE)` to decide between
  the stages (6 false positives in 42 desk samples). Nothing is
  aborted, interrupted or joined without a bound. There is at most one wait
  per process: the second call (from `OnDestroy`) and a call made from a
  message that stage 2 delivered return at once, and so does a call when the
  thread never started, has ended, or is the caller. The result is logged at
  the Diagnose level (how long, how it ended, how many wake-ups were for a
  message); only a wait that ran out is a Warning.
  Measured at the desk with a stand-in game window on an MTA thread (rows
  413-420): a stuck thread is freed in stage 2, with only sent messages
  entering the stand-in's window procedure and a posted marker message left
  in its queue; a wait whose quiet stage is as long as its bound frees
  nothing; a healthy thread ends in stage 1 with no entry; a message that
  another thread sent and that is pending is not delivered in stage 1; a
  thread that sleeps in a managed call is waited for exactly the bound and
  reported as not ended. Measured in the game on a second machine (the full
  account, with its limits, is [What was measured in the running
  game](#what-was-measured-in-the-running-game)): with a consumer that
  disposed before the quit was announced, 8 sessions with the final sources
  (7 in the main menu, 1 in a raid), the game ended by itself; among them were
  one quit started by `WM_CLOSE` posted to the game's window and one with
  `Dispose()` plus `Application.Quit()` in one frame. In 7 of them (6 in the
  main menu, 1 in a raid) the library's result line named the second stage,
  281 to 289 ms after the announcement in the 6 main-menu sessions and 335 ms
  in the raid; the 8th ran with default logging and has no library line.
  Early disposal had hung the game in 5 of 5 sessions with the build that has
  the stopping rule and no wait, and in 3 of 3 with 1.13.0, which has
  neither; with the stopping rule those windows were closed while the library
  was not yet stopping. In the 7 sessions with the result line the
  test plugin logged three focus signals from the game, nested inside
  `Application.quitting`: `OnApplicationPause(false)`,
  `Application.focusChanged(true)`, `OnApplicationFocus(true)`, 259 to 277 ms
  after the announcement in the main menu and 280 to 317 ms in the raid; the
  8th session showed the same three. In
  the 7 main-menu sessions that ran the second stage (one of them with
  default logging) the log holds no line of level Error, Warning or Fatal
  after `Application.wantsToQuit`. A consumer that disposes in `OnDestroy`
  with nothing stuck, or not at all: the thread ended 5 to 18 ms after the
  quit was announced in 7 of 7 sessions (4 with the final sources, 3 with an
  earlier build of the wait), with no focus signal logged. With the thread
  put to sleep for 15 s by the test plugin, one session with the final
  sources, the Warning was logged 2002 ms after the announcement and the game
  ended, a thread abort having ended the sleep 3134 ms after it; the second
  stage ran to the bound there and no focus signal was logged. The same
  sleep ended without the wait too, about 1.1 s after the announcement with
  the build that has the stopping rule and 1.2 s after `wantsToQuit` with
  1.13.0, so that case shows what the give-up looks like and says nothing in
  favour of the wait. Not proven at the desk: the plugin's own call from
  `Application.quitting` and what the game's window procedure does with the
  delivered messages (the stand-in uses `DefWindowProc`); in the game the
  logs show the order of the signals and that the game ended, not which
  messages were delivered or which window procedure ran. Not measured: a
  healthy teardown slower than 250 ms, a thread stuck in a browser call, a
  quit by the game's own exit button or by Alt+F4, the plugin destroyed
  without a quit (concluded, not measured: the game's thread then waits up to
  the bound once). A quit in a raid was run once with overlays (the game
  ended, second stage, 335 ms) and once without any, with the final sources.
  Concluded from the structure of the loop, not measured: the bound can be
  exceeded by the time
  one delivered handler takes, and the end of the thread is noticed on the
  next 5 ms timeout. What no code can close:
  a thread stuck for longer than the bound in something that does not depend
  on the game's thread. Not measured: windows owned by an overlay window
  (DevTools, a file dialog) at the quit. Measured on CoreCLR with a window of
  a thread that ends without destroying it: Windows destroys it without
  entering its window procedure (no `WM_DESTROY`, no `WM_NCDESTROY`), so the
  managed thunk of the class procedure is not entered at the thread exit; this
  was not measured under Mono.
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
  for about 100 to 160 ms before the nudge at the desk (up to 291 ms in 7 walks
  in the game, see the end of this bullet): the longest wrong stretch of reads
  in the five final real-pointer runs with the recovery on was at most 160.3 ms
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
  `mouseenter`; on the document 1 `mouseout` and 1 `mouseover`; 1 `mousemove`
  at the pointer's position and none for the point outside the page. The
  enter follows the leave about a millisecond later (0.4 to 1.2 ms in ten
  pairs, on the page's own clock). That is for mod authors in
  [API.md](API.md). Not measured: elements deeper in the hover chain than
  the root and the element under the pointer, whether a `:hover` style is
  visibly lost in between (whether a frame is drawn between the leave and the
  enter), CSS cursor keywords that the browser draws from its own bitmaps,
  and a page that reacts to the leave and the enter in the game; the
  standard system cursors come with an id, and the recovery acts only on a
  name without one, so a page that uses only those is not expected to be
  affected (not measured for every keyword). The names: the private fields
  `currentCursor`, `cursorChanges` and `compositionController` keep their
  names and meaning, because consumers were promised that. The three
  counters the probe reads (`cursorFreedNames`, `cursorCopiesShown`,
  `cursorNudges`) are always kept. The probe's staged rows (`CC31` to `CC48`
  and `CC35b`, `SOB15`) also call `nudgeStuckCursor`, `noteFreedName`,
  `clearStuckRecord` and `releaseMouseForClickThrough`, and read or set
  `stuckLastNudge`, `lastButtonUp`, `cursorChanges`, `pointerOver`,
  `haveMouse`, `isVisible`, `compositionController`, `cursorChangedCallback`
  and `options` by name; renaming them breaks those rows, not consumers (a
  renamed counter makes the staged rows INCONCLUSIVE, not FAIL). In the game
  the recovery was run in a test with a driver that moves the real pointer
  over an interactive HUD, on a second machine: with it on, no wrong cursor
  lasted 500 ms or longer in 7 walks of 150 s at 60 frames per
  second, the longest 291 ms; with it off, the wrong image stayed for 500 ms
  or longer in 6 of 9 walks. Seven walks are a small sample, and 3
  stretches of 150 to 499 ms did occur in them; the account with its limits
  is [What was measured in the running
  game](#what-was-measured-in-the-running-game).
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

### Two builds from one set of sources

SPT 4.1.x runs a Mono build of the game on Unity 2022 with BepInEx 5, and its
plugins target net472. SPT 5.0.0 runs an IL2CPP build on Unity 6 with BepInEx 6
on .NET 10. The library has a build for each, from one repository. The
descriptions elsewhere in this part that name Mono or the runtime's thread
abort are about the 4.1 build.

- **Shared sources, one symbol.** The 4.1 projects own the sources. The 5.0
  projects (`WebOverlay50`, `WebOverlay.Demo50`,
  `tools/GameTest/Consumer50`) compile the same files with the symbol `SPT50`
  and take BepInEx and the game's interop assemblies from NuGet packages, so
  they need no game folder to build. What differs sits behind `#if SPT50` in the
  shared files, or in a small file that exists only in a 5.0 folder
  (`Platform.cs`, `WebOverlayDriver.cs`, `DemoDriver.cs`,
  `GameTestMessages.cs`). The [in-game engine](#the-in-game-engine-spt-50) is a
  folder that only the 5.0 build compiles. Assembly name, namespace and plugin
  GUID are the same in both builds, and so is the public API apart from that
  engine's types.
- **A component forwards Unity's messages.** Under BepInEx 6 on IL2CPP the
  plugin class is a `BasePlugin`, a plain object that Unity sends no messages.
  `Load` adds `WebOverlayDriver`, a `MonoBehaviour` that hands `Update`,
  `LateUpdate` and `OnDestroy` to the plugin, which keeps all of the logic. The
  plugin is held in a static, because the interop builds the managed object
  through the pointer constructor, which can carry nothing else. Each forwarder
  catches everything and warns once, since an exception that escapes `Update`
  would be logged every frame. If the component cannot be added, one warning
  says so, main-thread events are not delivered at all and the cursor handling
  does not work. The events never fall back
  to the library's thread: queued and never delivered is the safe failure.
- **The quit signal is subscribed through `add_quitting`,** with a converted
  delegate that is kept, so that `remove_quitting` is handed the very object
  the game was given and nothing depends on what a second conversion of the
  same method would return.
- **The game window search is retried.** BepInEx may load plugins before the
  game window is visible, so a search that failed in `Load` is repeated from the
  driver's `Update`. It gives up with a warning once 10 s have passed and at
  least 10 tries were made: time, because the frame rate during the game's start
  varies widely, and a minimum of tries, so that one long hitch does not use up
  the time.
- **The cursor bridge resolves the game's event by reflection.** The game's
  assemblies are loaded on first use, so one that nothing has touched yet is not
  among the loaded ones. When the walk over those finds nothing, the type is
  asked for by its assembly-qualified name, which loads it. With the diagnostics
  setting on, one line says whether the event was resolved, because the fallback
  (setting the cursor directly) works well enough to hide that it is in use.
- **The log sinks are guarded.** Most lines are written on the library's thread,
  and on .NET an exception that leaves a thread ends the process. A log listener
  that throws must not be able to do that, so both sinks catch everything.
- **The quit's wait does not call `Thread.Join`.** On .NET 10 `Thread.Join`
  called from a single-threaded apartment lets Windows deliver the messages that
  other threads sent to the caller. The game's main thread is such a thread on
  5.0. The 5.0 build therefore looks at `Thread.IsAlive` and sleeps one
  millisecond at a time (`OverlayHost.endedWithin`); the measurement behind that
  is under [SPT 5.0](#spt-50). The 4.1 build keeps `Thread.Join`. .NET 10 also
  has no thread abort.
- **The library's thread is not attached to the game's runtime.** A handler
  under `EventDispatch.OverlayThread`, which stays the default in both builds,
  must not touch game or Unity objects; this is the rule the API has always
  stated, and on 5.0 it is not a matter of style. Queue what you learn and act
  in your own `Update`, or use `EventDispatch.MainThread` or
  `EventDispatch.Manual`. After `Dispose`, the pending answers of a `Manual`
  handle are delivered on the library's thread in both builds, which on 5.0 is
  the unattached one.

### The in-game engine (SPT 5.0)

`InGameOverlays.Create` shows a page that is rendered by the browser the game
ships and drawn by the game, on screen or on an object of the mod's own. There
is no window. Arrived in 1.16.0, in the 5.0 build only. What the rest of this
part says about windows, WebView2 and the library's own thread does not apply
to it. The measurements it rests on are listed under
[The in-game engine, before its code was written](#the-in-game-engine-before-its-code-was-written)
and [The in-game engine, in the running game](#the-in-game-engine-in-the-running-game).

#### Why there is a second engine

- **A window is not part of the game's picture.** A page the game draws is:
  it can be put on an object in the game world, and it is meant to go
  wherever the picture goes. It is also meant to be there in exclusive
  fullscreen, where the window engine refuses to show a window, and in
  recordings of the game. Exclusive fullscreen was run (the sixth, seventh and
  eighth session); recordings were not tested.
- **It is an addition.** `WebOverlays.Create` and the window engine are as
  before. The two share the `IWebOverlay` contract, the options, the channel
  envelopes, the page shim (`ChannelProtocol`) and the log. No browser view,
  canvas or input node is made until a mod creates an in-game overlay; until
  then the engine's frame finds nothing to do. The 4.1 build has none of it.
- **The library ships no part of that browser.** It uses what is in the game
  folder.

#### The files

All of it is in `WebOverlay50/InGame/`. Outside that folder,
`WebOverlayDriver.cs` calls its frame and its shutdown.

| File | What it holds |
|---|---|
| `InGameApi.cs` | the public types: `InGameSurface`, `InGameOptions`, `IInGameOverlay` |
| `InGameOverlays.cs` | the public factory, and the private copy of the options |
| `InGameOverlayHandle.cs` | what a consumer holds: where handlers run, latched events, answers given once |
| `InGameHost.cs` | the command queue, the frame, `IsAvailable`, SPT's shop setup |
| `InGameView.cs` | one overlay's state: start-up, load state, navigation, messaging, visibility, input |
| `InGameBrowser.cs` | one view of the game's browser, and its events as plain managed ones |
| `InGameScreen.cs` | the library's canvas, one item per overlay, the click blocker |
| `InGameInput.cs` | which overlay has input, the lock on the game's controls, keys |
| `InGameScripts.cs` | the scripts that run in the page; text work only |

- **Browser types and game types stay in their own files.** Types of the
  browser's interop assembly are named in `InGameBrowser.cs` and
  `InGameScreen.cs` only, types of the game (`EFT.*`) in `InGameInput.cs`
  only. Both sets are generated from the installed game and can change with a
  game update. A type or member that is missing throws when the method naming
  it is compiled, which is at the call of that method, so a `try` inside it
  never runs. Calls that could meet such a type therefore go through methods
  that are not inlined, or through lambdas, with the `try` in the caller, and
  `InGameHost` names none of them, so that it loads when the browser's assembly
  is missing. The intent is that a failure costs one part and not the rest:
  without the assembly `IsAvailable` is false; when creating a browser view
  fails because a part of the browser is missing, the engine gives up for the
  session and its overlays fail with `EnvironmentFailed`, window overlays
  untouched; a part missing in a later call costs that call, with one warning;
  with the game's input types changed a panel is still shown, takes no
  keyboard and mouse, and its close keys still hide it. This is how the code is
  arranged. None of these failures was provoked in the game.
- **SPT is reached by reflection, and nothing is patched.** There is no
  reference to an SPT assembly and no Harmony patch.

#### One thread and one queue

- **Everything that touches Unity, the game or the browser runs on the game's
  main thread.** The driver component calls `InGameHost.Tick` from `Update`
  and `LateTick` from `LateUpdate`. The library's own thread has no part in
  it; it is not attached to the game's runtime.
- **A consumer's call never runs inline,** also not from the main thread: it
  is queued, so a call made inside an event handler cannot re-enter the view
  that raised the event. `Tick` drains what was waiting when it began, so a
  command that posts another one cannot hold the frame. `LateTick` drains once
  more, so that a call from a plugin whose `Update` ran after the driver's
  still reaches the browser in the same frame.
- **The queue is bounded like the window engine's:** 4,096 droppable commands
  in all and 1,024 per overlay. Obligations are never refused and count
  against neither: `Dispose`, `Hide` without a completion, `SetInput(false)`,
  `PointerUp`, and the answers owed to callers and to the page. A `Hide` with
  a completion is droppable and answers `QueueRefused`. The two numbers are
  taken over from the window engine and were not measured here.
- **Events arrive on the game's main thread** under `OverlayThread`, the
  default, and under `MainThread` alike; `Manual` queues them for
  `PumpEvents`. After `Dispose` no event is raised (a window overlay still
  raises `Closed` and `VisibilityChanged` for a visible one under the default);
  answers still owed are given once. `PumpEvents` runs only the answers that
  waited when it began: a callback that asks again while the command queue is
  full is answered into the same queue at once, and draining until empty would
  then never return on the main thread, which alone empties the command queue.
- **Nothing is awaited.** The start-up tasks of the browser and of its canvas
  component are looked at once per frame.
- **An overlay whose frame throws 30 times in a row is failed.** The number is
  a choice, not a measurement.

#### The life of an overlay

| State | What happens | Deadline |
|---|---|---|
| `New` | options checked, SPT's shop setup, browser view made | - |
| `Starting` | the view starts; then transparent background, popups, downloads and the browser's dialogs off | 90 s, then `ViewFailed` |
| `Warming` | a first load of `about:blank` | 10 s, then on anyway |
| `Registering` | the page scripts are registered; two frames pass | - |
| `Proving` | `about:blank` again, waiting for the page script to report in | 2 s after the load, 10 s in all; then on without channels (`ChannelsFailed`): no `window.overlay` and no raw bridge |
| `Attaching` | screen overlays only: the screen item starts | 10 s, then `ViewFailed` |
| `Ready` | the recorded target is loaded, a parked `Show` is applied or superseded, `Ready` is raised | - |
| `Failed`, `Closed` | the end | - |

- **Failing is one path.** Input is given back, the screen item destroyed,
  `Closed` and `VisibilityChanged(false)` raised if the overlay was visible,
  every outstanding answer settled, the browser view disposed, then `Failed`.
  `VirtualHosts` and `AcceptCertificates` fail an overlay at `New`: the engine
  does not apply them.
- **The view keeps its own load state,** because this browser's load events
  carry no id. The same target again is a reload and keeps buffered sends and
  retained values; another target than the one already named drops both at the
  call that names it, also before `Ready`, not when its load starts, except,
  once `Ready`, an address that only moves to a fragment of the document
  showing, on the origin of the target named before, which keeps both. What the
  mod sends right after the call waits in the same outbox, and a drop at the
  start would take it along. A call that is rejected drops nothing. What was
  sent before any page was named is spared until a load of the view's own has
  started a document (`pageStartedOnce`): the first call that names a page marks
  the waiting entries (`Pending.Unaimed`) and notes the retained channels
  (`unaimedChannels`, `keepForFirstPage`), and `forgetForRetarget` keeps those.
  A value set again after a page was named counts as that page's. A start
  reported too late to count as the view's own leaves the flag to
  `tryBecomeReady`. A dropped script or
  question of the mod is answered null at once. A load the browser has not
  started after 10 s is reported as failed, with a warning that says that an
  address answering with a download ends like this.
- **A view disposed while it is still starting** is closed when its start-up
  is over, after 120 s at the latest. A handle disposed before its queued
  creation runs creates no view and starts no shop setup for it.
- **A renderer that ends** is answered by loading the page again, twice in an
  overlay's life; after that the overlay fails with `RendererCrashed`. The limit
  is checked right before the reload it guards. While that reload has not been
  reported as started (`recovering`), a further report is taken as the same end:
  it is not counted and loads nothing. No time window decides it: one end can be
  reported for the view and for the browser's process, how far apart was not
  measured, and a window would also take in separate ends that follow each
  other closely. A report after the reload has started counts as a further end.
  The flag is set after `loadTarget()` returns, from whether a start is still
  awaited, because the browser's events arrive inline; any other load and the
  start of a load of the view's own clear it. When the 10 s watch for a load
  start runs out on a recovery, the overlay fails with `RendererCrashed`
  instead of reporting a page that did not load, because the view may not load
  anything any more. A failed browser process is handled the same way; the
  subscription to that event is marked as made only after it succeeded, so that
  a later view tries again.
  The reload goes to the same view. The documentation of the browser's maker
  says a view whose process ended is to be destroyed, so this step rests on what
  was observed: two reloads and the failure after them in the tenth session, on
  one machine with one build of the game, ends provoked with `Page.crash` on a
  panel. After an update of the game or of its browser this is to be run again.
  A failed browser process, a reload that does not start and an end on a HUD or
  a detached overlay were not provoked. The 10 s watch ends with the reported
  start; a reload that starts and does not finish does not fail the overlay. A
  reload of the address shown, where it has a `#` part, goes through the view's
  own reload call (`reloadInPlace`), and no run of that after an ended process
  is recorded. A renderer end reported before the overlay is ready is not
  answered by a reload: the overlay fails with `RendererCrashed`. The two
  listeners are registered only after a view has started (`subscribe`), so a
  start failure of the browser process before that is left to the start-up path
  (`stepStarting`, `ViewFailed`) (read from the code, not run).
  Where there is no page of the mod to load (none was set, or it had been
  given up), no attempt is counted, and the warning says that none is loaded
  and to call `Navigate` or `LoadHtml`.
- **At the quit the library disposes no browser view itself.** The canvas and
  the input node are removed and the queue forgotten. The browser's canvas
  component disposes the view inside it when it is destroyed (read from the
  component, not watched at a quit), so a screen overlay's view can go with
  the canvas; the browser's processes are left to the game. Whether one stays
  behind was not measured.

#### The page side

- **The scripts are registered through the browser's DevTools channel, after
  a first blank load.** The browser's own page-load scripts run after the
  page's, which is too late for `window.overlay`. A DevTools registration on a
  new view missed its first document; with a blank load before it, the next
  document had it (measured). The channel sends no reply, so the `Proving`
  step is what shows that the registration took.
- **The core script gives the page the bridge the window engine's shim
  expects.** It defines `window.chrome.webview` over the browser's own message
  object (`window.vuplex.postMessage` out, the `vuplexmessage` event in, and
  the `vuplexready` event for a document in which the object comes later), then
  runs the library's unchanged shim, defines the runner for script results and
  says hello. It runs only in the top frame of an inline document (`data:`,
  `about:`) or of an allowed origin. A foreign document and every frame get no
  bridge and no `window.overlay`. When the mod navigates to a new origin, a
  new copy with the longer list is registered and the load waits two frames;
  older copies stay and do nothing there.
- **For an origin first named after start-up, the user scripts run first.**
  This concerns an `http` or `https` origin that is not in `AllowedOrigins`
  and that `Navigate` names when the scripts are already registered. The new
  copy of the page script is registered behind the user scripts, so in pages
  there they run before `window.overlay` exists. Registrations cannot be taken
  back, because the channel returns no ids, so the order cannot be repaired
  that way. One warning per overlay says so where a registered user script can
  run on that origin, and asks for the origin to be listed in
  `AllowedOrigins` at creation. Origins listed there, pages from `LoadHtml`
  and a `Navigate` made before the scripts are registered (right after
  `Create`) are not affected. When the send of such a later copy fails, the
  origin is remembered (`coreStale`) and the next `Navigate` to it tries again.
- **Channels depend on the core script alone.** `registerBundle` reports
  `ChannelsFailed` when `Page.enable` or the core script, which comes first, is
  not accepted for sending; pages then have neither `window.overlay` nor the raw
  bridge, and only `ExecuteScript` and the picture work. A user script that is
  not accepted gets its own warning, and the start goes on.
- **A token stands in for the sender.** A message of this browser names no
  sender. Each overlay has a random token of 32 hex digits, held in a closure
  of the core script, which puts it in front of every message; the host drops
  what does not start with it. The post function is taken the first time the
  script sees it, so that a page replacing it later is not handed the token.
- **The hello names the document:** `inline`, or its origin. A document
  becomes ready on the finished load plus a hello that fits the target. A
  document whose hello names another allowed origin gets no send of the mod's,
  and buffered sends are dropped, with a null answer for the scripts and
  questions among them. It does get the answers to its own requests
  (`answerAsker`, below), and its messages and requests reach the mod. A request
  the mod makes while that document is showing ends at its deadline. Another
  document of the target's origin that the page
  loads by itself (a link, `location.reload()`) is accepted by its hello.
  Without a hello for 2 s, a document the view loaded itself is taken as ready
  with a warning (from an address, after a look at where the browser is); one
  the page went to on its own gets nothing and no `PageLoaded`.
- **The browser's address property does not decide which document is
  loaded.** It reports nothing for a first `LoadHtml` (measured), after markup
  it can keep the address from before (read from what the first session
  showed), and a page can make the browser report an address it never went to
  (measured). It is asked only where no hello came, and for moves to a
  fragment.
- **A script with a result is wrapped.** This browser returns a plain string
  conversion, not JSON (measured), so the runner evaluates the script and
  hands back its JSON text. Where the page's policy forbids `eval`, the script
  is run without the wrapper (the refused attempt ran none of it), so that its
  effects happen, the answer is null and one warning says why. The 10 s for a
  result count from the moment the script is handed to the page; until then it
  waits like any send (the window engine has no time limit on a script). A
  settled script lets go of the mod's callback and of its text, because the
  browser holds on to its own callback until it answers.
- **A request ends with the document it was handed to.** The view notes which
  document got it (`SentTo`), and when the next load starts, or the view closes
  the document, those requests are answered null like the running scripts: the
  next document does not know their ids. A start that ends in no new document
  does that too (read from the code). Questions still in the outbox stay; they
  are bound to no document and follow the target. An answer has to name the
  channel that was asked.
- **A move or resize is refused to the document that asked,** also when that is
  not the mod's target: the refusal is posted straight to the browser, not
  through the outbox. The page's gesture call has no timer of its own, and the
  answer carries nothing of the mod's.
- **A reply goes to the document that asked.** When the asking document is the
  current one and `showsAnotherDocument` holds, `deliverReply` posts the reply
  of an `OnRequest` handler straight to the browser, and `leaveForElsewhere`
  calls `answerAsker` for replies already buffered, before it drops the outbox.
  Unlike a refusal, a reply carries the mod's data, so a document on any origin
  the mod allowed reads what the handlers return. The view counts a new document
  only at the browser's start report, which follows the change; a reply posted
  in between can reach the new document.
- **User scripts** are registered one each, with the window engine's limits,
  origin and frame rules, so a syntax error stops only its own script. One
  difference: a script without `Origins` is registered as it is, so it also
  runs in a foreign document for as long as that one is there.
- **Permission requests are refused by an order to the browser.** The library
  sends one `Browser.setPermission` message with the setting `denied` over the
  DevTools channel for each of: geolocation, notifications, camera,
  microphone, clipboard-read, midi (with and without sysex), display-capture,
  accelerometer, gyroscope, magnetometer, ambient-light-sensor,
  idle-detection, local-fonts and window-management. Writing to the clipboard
  is left alone on purpose, as a window overlay's page may do that too. The
  orders are sent when the page scripts are registered and again every 2
  seconds, together with the download order. The setting is browser-wide: it
  also applies to the game's own browser pages (the shop) while an in-game
  overlay exists. A send that fails does not end the loop over the list or the
  repeat, and permissions are ordered even when the download order was not
  accepted. The channel returns no answers, so a permission name that
  the browser does not know fails without the library being able to tell.
- **The repeat is faster after a view was closed.** The browser drops such
  overrides when another view's channel closes (measured in the sixth
  session). So for 3 seconds after the engine disposed one of its views, the
  other views send their orders every 250 ms, and at once if the last send is
  older than that. A view that the game itself closes (the shop) is not
  noticed by the engine; there the 2 second repeat applies.
- **The library sets nothing for password saving or autofill** here, where the
  window engine switches both off.

#### Navigation: there is no veto

- **This browser cannot be told to refuse a navigation,** and stopping one
  after the fact did not work (measured). So the engine shuts the new document
  out instead: nothing is taken from it or sent to it, one warning names the
  address, and the mod's target is loaded again in the next frame. Three such
  returns within ten seconds end in a blank page until the mod calls
  `Navigate` or `LoadHtml`; `Failed` is not raised. Allowed are the origins the
  mod has navigated to and `AllowedOrigins`, and for a markup target `data:`
  and `about:`.
- **The foreign document is on screen for the frames in between,** and a send
  or script issued in the instant of the navigation can still reach it.
- **A reported address is weighed before it is acted on,** because a page can
  make one up. It counts at once while the current document is not ready yet,
  or within half a second of a load start. For a ready document without one it
  waits half a second for a start and is then ignored with a warning. A second
  navigation to the same foreign address brought no report at all (measured),
  so a document that the page went to on its own and that has said no hello is
  also asked for its address after 250 ms.
- **A move to a fragment** of the loaded address stays inside the document.
  The very same address with its fragment is reloaded instead. A fragment move
  on an allowed document of another origin than the target makes that document
  the target without a load: what was kept for the old target is dropped and
  the shut-out is lifted, since no new load would do it.
- **`https` to another machine needs `AllowedOrigins`.** With SPT this browser
  does not check certificates (see
  [SPT's shop setup, run early](#spts-shop-setup-run-early)), so a `Navigate`
  to a remote `https` address is refused unless its origin is listed; refused
  as the first target it fails the overlay with `ViewFailed`, so that a mod's
  fallback runs. This is a decision. It covers the page's own address only:
  what a page pulls from a remote `https` address (scripts, styles, images,
  requests, frames, redirects) is neither filtered nor checked. A page at a
  local `https` address loads: the SPT server's own page at `127.0.0.1` was
  shown, with `window.isSecureContext` true and `window.overlay` there.
- **Markup is limited to 1,400,000 characters,** because it travels as a
  `data:` address. The limit is a choice; 308,333 characters were loaded in
  the game, and where the browser itself would stop was not measured.

#### Downloads

- **The browser's own switch was not enough.** When a view has started, the
  library calls the browser's download switch (`SetDownloadsEnabled(false)`).
  With that alone, a link with a `download` attribute and a `data:` address,
  clicked by script, wrote its file into the Windows user's Downloads folder
  (the fourth session, one run). The call had not failed.
- **So the browser is also told over the DevTools channel:**
  `Page.setDownloadBehavior` with `behavior: deny`. `registerBundle` sends it
  after `Page.enable`, whether or not that send was accepted, and before the
  page scripts, and `keepDownloadsDenied`
  sends it again, with the permission orders, every two seconds while the view
  lives (every 250 ms for 3 seconds after the engine closed a view). The
  setting belongs to the browser, not to the view; the repeat is there in case
  the browser drops it when another view's channel closes, which was measured
  for permission overrides and not for this setting. A send that fails is
  warned about and the repeat goes on, since a later one may get through; the
  first failed repeat of a view has a warning of its own.
  `AllowDownloads = true` is answered with a warning and changes nothing.
- **What was seen with it** (the fifth session): five tries wrote no file. A
  link to a `data:` address, the script that had written a file in the session
  before; a link to a `blob:` address; a frame pointed at a
  `data:application/octet-stream` address, which was never seen writing a file
  without the block; the first script again from a HUD after a second panel had
  been created and disposed; and a `download` link to the own address of a page
  at a local `https` address. The block logs nothing when it refuses. The
  game's shop opened with its content with the block active.
- **A download started by a server's answer** wrote no file, by a clicked link
  or by `Navigate` (the sixth session, and `Navigate` again in the seventh).
  The Downloads folder's modification time changed both times in the sixth,
  so the browser appears to create something there and remove it.
- **Not measured:** whether the block also reaches the shop's own pages while
  an in-game overlay lives (no download was tried there; the shop's category
  lists worked with it in force), and whether the browser drops it when another
  view's channel closes.

#### Input

- **A wish and a state.** `SetInput` and `TakeInputWhenShown` record a wish.
  An overlay holds input only while the wish is set and it is ready and
  visible; a panel also only while no empty shape parks it. A HUD never does.
- **The game is held back by a node on its input tree.** All of the game's
  input goes through one tree, which asks its children from the end of its
  list, and the player registers with low priority (read in the game's
  client). `InGameInputNode`, a class injected into the game's runtime, is
  kept at that end and put back when a raid starting or ending has moved it.
  It blocks every command except those that end something already begun, so
  that a key held at that moment does not stay pressed in the game, empties
  the axes and asks for a free cursor. The game's event system for its
  interface is switched on under a flag of the library's own (64; the game
  uses 1 and 2), because in a raid there is none without it (measured), and a
  click would not reach the page.
- **Overlays with input form a stack** (`InGameFocus`). The first one engages
  the lock and the last one releases it. The top one has the keyboard and the
  close keys; a click on a lower panel makes it the top.
- **The release is deferred** to a later frame, and after a close key, `Hide`
  or `SetInput(false)` until no close key is held, plus a frame (2 s at most).
  It was added so that the press that closes a panel does not reach the game
  as well.
- **The keyboard is handed over late.** After the top changes, the next one
  gets it once no key or mouse button is held, plus one frame (2 s at most).
  The wait was added after the panel below had received the closing Escape as
  a keydown, and the extra frame after it had still received the release.
- **The browser types to the canvas component that was clicked last,** so the
  library points it at a panel that was opened or raised by a key, and clears
  it when that panel gives the keyboard up. The clearing was added after the
  Escape that closed a panel had reached a page one frame later (measured);
  that the leftover focus was the cause was not shown.
- **Close keys are read from Unity by the library,** first thing in an
  overlay's frame. A key that types a character counts only with Ctrl or Alt
  held, not with AltGr; if none of the listed keys can close on its own, Escape
  is added. An empty or null `CloseKeys` gets Escape too, with a warning of
  its own, where a window overlay honours an empty list. A press does not count
  in the frame the overlay took input or
  became the top, and `Show`, `Toggle` or `SetInput(true)` from the frame in
  which a close key closed the overlay is ignored, so that one key can be a
  mod's toggle and a close key.
- **A detached overlay** gets its pointer from the mod and its keyboard from
  the browser's own keyboard listener while it has input.
- **A mod that feeds that pointer can ask what lies above.**
  `InGameOverlays.PanelCovers(screenPoint)` says whether a panel of any mod that
  takes the pointer covers the point, given as `Input.mousePosition` gives it,
  so that a press or the wheel there is not passed to the detached page as well.
  It asks `RectTransformUtility.RectangleContainsScreenPoint` with each such
  item's own container, as a click does, so the library computes no flip or
  scale. That `Input.mousePosition` is in the same pixels when the window has
  another size than the picture is assumed, not measured.

#### The picture on the screen

- **One canvas for all of it,** kept across scenes: screen space overlay, no
  scaler, so that one unit is one pixel, and sorting order 29000. With that
  order a panel was drawn over the menu, in a raid and over the shop, and a
  click beside it did not reach the game's menu bar (measured).
- **Each screen overlay is one item,** drawn by the browser's own canvas
  component (`CanvasWebViewPrefab`) around the view. A plain `RawImage` showed
  the page upside down or too dark and passed no pointer on (measured); the
  component showed it upright and in the page's colours, and passed clicks and
  keys on. It is told to let a drag reach the page, to keep page messages out of
  the log, and to scroll 100/12 times as far per notch.
- **The item is never deactivated,** because the component starts itself in
  Unity's `Start`, which an inactive object does not get. Hidden means fully
  transparent and no pointer target; the page stops rendering ten frames
  later, and a show after that reveals the item two frames after rendering is
  on again. Both delays are choices, not measurements.
- **One invisible blocker** covers the screen, so that a click beside a panel
  does not reach the game's interface. Every overlay with input holds it, panel
  or detached, from the moment it takes input: a panel shown after a pause takes
  the pointer only when it appears a few frames later, and a detached overlay
  has no item. It lies directly below the lowest item that has the pointer, and
  at the bottom of the canvas while none has it. A HUD is no pointer target and
  does not call for it.
- **Order:** `InGameOptions.Order`, within one number HUDs below panels, then
  a sequence number (`InGameHost.NextSequence`), later over earlier. An overlay
  takes it when its queued creation runs, not when its screen item is made,
  which follows a start-up of no fixed length. A panel that takes input, or is
  clicked and moves to the top of the input stack, takes a new number and so
  moves in front of the others with the same `Order`. In the fourth session a
  panel covered the HUD's status strip, a panel created later was drawn over an
  earlier one, and a click on the earlier one brought it in front.
- **The page follows its item's size.** The component is meant to resize the
  page; the library looks ten frames after a change and resizes it itself
  where that has not happened. A HUD follows the size of the game's picture,
  looked at once a second.
- **A panel's place is worked out from what the mod asked for**
  (`settlePanel` and `settle` in `InGameScreen`), at creation, in `SetBounds`
  and after every change of the picture's size. `SetBounds` x and y are pixels
  of the game picture from its top left, not desktop coordinates. A panel that
  fits the picture is kept wholly on it; one that is larger in a direction
  covers the picture in that direction, and the rest is cut off. A place never
  given stays centred. A width or height never given (neither in the options
  nor through `SetBounds`) is 80 % of the picture's width and 85 % of its
  height and follows the picture; a given size is in pixels and is not scaled.
  The asked values are kept and the real place is not written back to them, so
  that a panel that had to move for a smaller picture returns when the picture
  grows. HUDs and detached overlays are not affected: a HUD covers the picture,
  a detached overlay has no place.
- **A detached overlay has no item.** The mod takes the texture or a material.
  A resize kept the texture object in the one run that looked, and
  `TextureChanged` was never seen raised.

#### SPT's shop setup, run early

- **The conflict.** The game's shop uses the same browser. SPT prepares it
  when the player first opens the shop, by switching certificate checking off
  for the whole browser, and the browser takes that setting only while its
  process does not run. A browser view made before that made SPT's call throw
  and the shop did not open (measured).
- **So the setup runs before the first view.** While no browser process runs,
  `InGameHost.PrepareBrowser` calls
  `SPTushonka.Custom.Patches.ExpansionsOpenPatch.PatchPrefix()` itself and
  writes one Info line. Certificate checking is then off for the game's
  browser for the rest of the session, as SPT does it when the shop is opened.
- **Nothing to run** when no SPT shop assembly is loaded or SPT's mark, the
  field `_applied`, is already true. The first case writes one warning: with
  SPT's shop under another name the shop is at risk, and that line is all that
  says so.
- **A browser process that already runs** lets the overlay go on without the
  setup. If SPT's mark is false then, one warning per game session says that
  the library did not start that browser and that the shop may not open.
- **The shape is checked first:** a public static `PatchPrefix` without
  parameters that returns void, and a private static `bool` field `_applied`.
  A type, method or field that is missing or has another shape, or a static
  constructor that throws, refuses the overlay with nothing invoked. So does a
  setup that returns without setting its mark. A refused overlay fails with
  `EnvironmentFailed` and a text that asks for the shop to be opened once. These
  refusals are not remembered: the next overlay checks again.
- **A setup that throws is not run a second time.** SPT sets `_applied` before
  it does the work (read in SPT 5.0.0), so the library puts the mark back to
  false, for SPT's own first opening of the shop to run the setup again. It
  remembers the failure and refuses this and every later in-game overlay until
  a browser process runs, that is until the player has opened the shop; then
  overlays are created again.
- **A mark that cannot be put back** refuses every in-game overlay for the rest
  of the session, browser process or not, with a text that asks for a restart.
- **A setup that itself started the browser** refuses that one overlay and asks
  for it to be created again.
- **The error paths were run outside the game only,** in a console harness
  against the library DLL with a stand-in for SPT's type; none was provoked in
  the game. In the game the normal path ran: the Info line, and the shop opened
  with its content afterwards (the first, second, fourth and fifth session).

#### Known limits of the in-game engine

- **A superseded load can pass for the next one.** The browser gives no
  navigation identity, so the start report of a load that the mod has already
  replaced can be taken for the new load's. Whether the browser sends such a
  report was not established.
- **A request of the mod that is dropped without entering the outbox** (the
  document is elsewhere, or the outbox is full) is answered null at its
  deadline, as in the window engine.
- **The commands let through while input is held are chosen by name.**
  `endsSomething` in `InGameInput.cs` takes the prefixes `End`, `Finish`,
  `Release`, `Stop` and `ReturnFrom` and the suffix `End`, except
  `ScrollToEnd`. Compared with the game's list of 156 commands, `RestorePose`,
  `MumbleDropdownHide` and `ExitPinLockMode` are not matched. What they do
  cannot be read from the assembly; whether one of them is the release half of
  a held command would have to be measured in a raid, and was not.

## What was measured in the running game

There are two accounts here. The one for SPT 5.0 is [at the end of this
section](#spt-50). Everything before it is the full account of the one test of
1.14.0 in the running game on SPT 4.1. It was done on 2026-12-09 on a second machine: driven remotely, its
display reached through a virtual display adapter, 1920 x 1080 at 60 Hz. The
rows and the probe cited elsewhere in this document are desk measurements
and are not part of it. Every statement below is about the sessions counted
and about nothing beyond them.

The test ran no overlay of another mod. It ran the library's own test plugin
with up to three overlays: a framed panel, a display-only HUD and an
interactive HUD with image cursors (the cursor HUD below). About 40 other
plugins were loaded and created no overlay in the logged sessions. Three
builds were tested: the released 1.13.0; a build with the stopping rule, the
cursor fixes and the recovery but no wait; and the final sources of this
version, which add the wait. An earlier build of the same wait was run in 9
quit sessions, in all of which the game ended, and behaved alike. Every build
logs the same version line, so the builds were told apart by the hash of the
library file. In the sessions before the test plugin logged that hash the build
rests on the test plugin's ready line, on the wording of the library's own lines
and on the notes of the run. The file released as 1.14.0 was built after the
test, from the same code with the version number raised; the tested files all
logged 1.13.0, and the released file is not part of these measurements.

### The quit

The quit was started in three ways: `Application.Quit()` called by a test
bridge; a `WM_CLOSE` posted to the game window by a script; and the test
plugin's own `Dispose()` of all its overlays followed by `Application.Quit()`
in the same frame. The sessions ran in the main menu unless a row says
raid; the raid was one small map. "Panel first" and "panel last" give the
order in which the test plugin created its overlays; it always disposes the
panel first. Showing the panel puts it in front of the game, so the game's
scripts get `Application.focusChanged(false)`. "Disposes in" names where the
test plugin disposes its overlays: `OnDestroy`, `OnApplicationQuit`, in the
frame of the quit, or never, in which case the library's own shutdown closes
the windows.

*How hung and ended were told apart.* A game counts as hung when the process
stayed, not responding, until the tester ended it by its process id; that
happened in 10 sessions of the day. Six of them were read twice by a script:
the process did not respond, its CPU time was the same in both readings and
3 s after each, and the three overlay windows still existed. The four earlier
ones were read once, with the 3 s CPU check. A game counts as ended when the
process went away by itself and the next session could be started. From
12:59 on that is also noted at the time, 21 to 27 s after the quit began in
the 14 sessions of the final sources; for the earlier sessions it rests on the
notes of the run, and for three sessions of the build with the stopping rule in
which pointer walks (described below) came before the quit, only on the absence
of a hung game for them and on the next session having started. The log alone
cannot tell the two apart: the log of a hung session ends with the same last
line as a normal one and holds the test plugin's `OnDestroy` line.

*The cases.* One row per case. "Teardown" is the library's own figure where it
had one, "thread gone" the time from the announcement of the quit to the end of
the overlay thread, "second stage" the stage of the wait that ended it with the
time from the announcement. "The quit line" is the library's own log line for
the announcement of the quit, written only with the diagnostics setting on. The
"driver" is the test program that moves the real pointer and presses the left
button; the part on image cursors below describes it.

| case (layout, disposes in, quit by) | 1.13.0 | stopping rule, no wait | final sources |
|---|---|---|---|
| panel first, `OnDestroy`, `Application.Quit` | hung 2 of 2 | ended 1 of 1, teardown 14 ms | ended 2 of 2, thread gone after 15 and 18 ms |
| panel first, `OnDestroy`, `WM_CLOSE` | - | ended 1 of 1, teardown 11 ms | - |
| panel first, `OnDestroy`, left button held on the cursor HUD | - | ended 1 of 1, teardown 12 ms | - |
| panel last, `OnDestroy`, `Application.Quit` | ended 2 of 2 | - | - |
| panel last, `OnDestroy`, `WM_CLOSE` | ended 1 of 1 | - | - |
| panel last, `OnApplicationQuit`, `Application.Quit` | hung 2 of 2 | hung 2 of 2 | ended 3 of 3: second stage after 285 and 281 ms, the third with default logging |
| panel last, `Dispose()` of all, then `Application.Quit()` in one frame | hung 1 of 1 | hung 1 of 1 | ended 1 of 1, second stage after 289 ms |
| panel first, `OnApplicationQuit`, `WM_CLOSE` | - | hung 1 of 1 | ended 1 of 1, second stage after 288 ms |
| panel first, `OnApplicationQuit`, `Application.Quit`, driver pressing, button up at the quit | - | - | ended 1 of 1, second stage after 284 ms |
| panel first, `OnApplicationQuit`, `Application.Quit`, left button held on the cursor HUD | - | hung 1 of 1 | ended 1 of 1, second stage after 289 ms |
| raid, panel last, `OnApplicationQuit` | - | - | ended 1 of 1, second stage after 335 ms |
| raid, no overlay in the process | - | - | ended 1 of 1, no line about the overlay thread |
| two HUDs, no panel, `OnDestroy`, `Application.Quit` | ended 2 of 2 | ended 5 of 5, teardown 3 to 8 ms | ended 1 of 1, thread gone after 5 ms |
| two HUDs, no panel, never disposed by the mod, driver pressing on the cursor HUD | ended 1 of 1 (button state at the quit not recorded) | - | ended 1 of 1, thread gone after 8 ms (left button held) |
| overlay thread put to sleep for 15 s shortly before the quit, `OnDestroy` | ended 1 of 1 by a thread abort | ended 1 of 1 by a thread abort | Warning (its text names 2000 ms; logged 2002 ms after the quit line), ended 1 of 1 by a thread abort |

In all, 1.13.0 hung in 5 and ended in 7 of its 12 sessions; the build with
the stopping rule and no wait hung in 5 and ended in 9 of 14; the final
sources ended in 14 of 14. In the sleeping row the layout was panel last with
1.13.0 and panel first with the two newer builds, and the thread was put to
sleep 1.4 s before the quit with 1.13.0 and 1.1 s before it with the final
sources.

*With 1.13.0.* The game process stayed after the quit in 5 of 5 sessions of
three layouts, all with a framed panel opened in front of the game and two HUDs:
panel first with disposal in `OnDestroy` (2 of 2), panel last with disposal in
`OnApplicationQuit` (2 of 2), and `Dispose()` of all overlays plus
`Application.Quit()` in one frame (1 of 1). With the panel last and
disposal in `OnDestroy` it ended in 3 of 3 (2 by `Application.Quit`, 1 by
`WM_CLOSE`), and with two HUDs and no panel it ended in 3 of 3. 1.13.0 has
no handler for `Application.quitting` and wrote no line about the quit in
any of its sessions (the only library line after `Application.wantsToQuit`
in its twelve logs is a Warning about an aborted action in the sleeping
session), so the window state at its quit is not recorded. That the
panel was the active window is known from the game's focus-lost line when
the panel was shown, or from a library line 3.7 s before the quit in one
session, not from the quit itself. The button state at the quit is not
recorded either: in the session with two HUDs where the driver pressed and
held the left button, the driver counted 10 presses and 10 releases with no
release failure, read the button as up at its end and held a press for about
0.7 s. The library's line that a HUD asked for the keyboard focus and was
refused is in the log for each press made before the quit began: 9 lines
for the 10 presses, the ninth 0.67 s before the quit was dispatched, while
the tenth press came about 0.3 s after `Application.wantsToQuit` and has no
line. So the quit began near the end of the ninth hold. Why the creation
order of the panel decides between hang and no hang is not known. No
1.13.0 session had the panel first together with disposal in
`OnApplicationQuit`, and none had the panel alone.

*With the stopping rule and no wait.* Leaving the windows to the thread exit
ended the layout that hung 1.13.0 with disposal in `OnDestroy`: the game
ended in 3 of 3 sessions with the panel first and disposal in `OnDestroy`,
and in 5 of 5 sessions with two HUDs in which pointer walks came before the
quit. It still hung in 5 of 5 sessions in which the mod disposed before the stop
was announced: those windows were closed while the library was not yet stopping,
so the rule to leave the windows did not apply to them. The wait was added for
those. None of the ten hung games ran a build with the wait.

*With the final sources.* The game ended by itself in 14 of 14 sessions: the
layouts with early disposal in 8 sessions (7 in the main menu, one of them
started by `WM_CLOSE`, one with the left mouse button held on the cursor
HUD, one with default logging, the library's line on in the other six
showing 281 to 289 ms; 1 in a raid, 335 ms), the panel in front with
disposal in `OnDestroy` in 2 sessions (15 and 18 ms), two HUDs without a
panel in 2 sessions (5 and 8 ms, one of them never disposed by the mod), a
raid quit without overlays in 1, and one quit with the overlay thread put to
sleep, treated below. These 14 sessions are not 14 independent proofs that
the reported hang is cured. Nine are main-menu sessions in layouts and quit
forms that hung 1.13.0 or the build without the wait (the 7 with early
disposal and the 2 with disposal in `OnDestroy`), one is the raid session
with early disposal, which has no hung control, and the 2 sessions with two
HUDs and no panel are the set that a player's report describes, in which
1.13.0 ended too (3 of 3), so they show nothing about the wait. One is the
thread put to sleep and one a raid without overlays.

*Order and timing of the quit signals.* The logs of 49 sessions were read:
45 in the main menu and 4 in a raid. In every one of them the test plugin
logged `Application.wantsToQuit`, `OnApplicationQuit`, `Application.quitting`,
`OnDisable` and `OnDestroy` in this order, in one frame, on thread 1; that
includes the hung sessions. In the main menu `OnApplicationQuit` came 3 to
17 ms after `Application.wantsToQuit` and the library's quit line (builds
that have it, diagnostics on) 17 to 41 ms after `OnApplicationQuit`. The
test plugin's own `Application.quitting` line came 18 to 43 ms after
`OnApplicationQuit` in the 26 sessions of builds without a wait (12 with
1.13.0, 14 with the stopping rule), and 28 to 48 ms in the 6 main-menu
sessions where only the first stage of the wait ran. In the 4 raid sessions
`OnApplicationQuit` came 17 to 39 ms after `Application.wantsToQuit` and the
library's quit line 26 to 38 ms after `OnApplicationQuit`; the test plugin's
`Application.quitting` line came 26 ms after `OnApplicationQuit` where there
was nothing to wait for, 55 ms where the first stage sufficed and 363 and
369 ms where the second stage ran. The library's handler for
`Application.quitting` ran before the test plugin's in every session that has
the library's quit line; the order follows the order of subscription and is
not guaranteed for other mods. From the test plugin's own
`Application.quitting` line, `OnDisable` followed 410 to 555 ms and
`OnDestroy` 416 to 562 ms later in the main menu, and `OnDisable` 0.94 to
1.25 s later in the 4 raid sessions.

Measured from the library's quit line, the test plugin's `Application.quitting`
line came 0 to 2 ms later where there is no wait or nothing was waited for
(the 14 sessions of the stopping rule, and the raid without overlays), 6 to
21 ms later where the first stage sufficed (7 sessions), 283 to 293 ms later
where the second stage ran in the main menu (10 sessions with the final
sources and the early build), 336 and 338 ms later in the 2 raid sessions
with the second stage, and 2003 and 2005 ms later where the wait ran
out (2 sessions). So the wait postpones the rest of the quit by its own
length plus 1 to 4 ms in the 14 sessions where the second stage ran or the
wait ran out (1 to 5 ms over all 21 sessions with a wait and a quit line).
In the main menu `OnDestroy` follows the test plugin's `Application.quitting`
line by 423 to 485 ms in the 13 sessions where the second stage ran or the
wait ran out, and by 416 to 485 ms in all 19 main-menu sessions with a wait,
against 420 to 562 ms in the 26 without a wait; in the raids by 1.06 to
1.25 s with a wait (3 sessions) and 0.95 s without (1 session).

Where the mod disposed in `OnDestroy` or not at all, the overlay thread was
gone within 5 to 18 ms (7 sessions: 4 with the final sources, 3 with the
early build of the wait). Where it disposed before the quit was announced,
in `OnApplicationQuit` or right before `Application.Quit()` (13 sessions: 8
with the final sources and 5 with the early build, 11 in the main menu and 2
in a raid), the quit took about 0.3 s longer and the test plugin logged the
three focus callbacks described below. So in these sessions with the wait the
placement of the disposal made no difference to whether the game ended; it
changed how long the quit took. No mod other than the library's test plugin
was tested.

*Where the first stage sufficed.* In 7 sessions, 4 with the final sources and
3 with the early build, the thread ended within the 250 ms of the first
stage: after 15, 18, 8 and 5 ms with the final sources, 17, 15 and 9 ms with
the early build. Of the 4 with the final sources, two had the panel in
front, the foreground, the active window and the keyboard focus being the
panel's window at the quit line, and the mod disposed in `OnDestroy`; that
is the layout that hung 1.13.0 in 2 of 2 sessions. One had two HUDs, never
disposed, with the capture on the cursor HUD; one had two HUDs after pointer
runs. In these 7
sessions the log has one line "window left for the thread exit to destroy"
per open overlay window and no focus signal during the quit, neither the
marked form of the quit-order line nor a plain focus line after the quit
began. That is a statement about what was logged, not a guarantee of the
code.

*Where the second stage was needed.* In 7 sessions with the final sources, 6
in the main menu and 1 in a raid, the test plugin disposed its three overlays
21 to 54 ms before the library's quit line. At the quit line the game's own
window is the foreground and the active window, the keyboard focus is on an
overlay window that is no longer in the library's list of open overlays, and
the panel's handle is already disposed. Measured from the quit line:

| | main menu (6 sessions) | raid (1 session) |
|---|---|---|
| `OnApplicationPause(False)` reaches the test plugin | +259 to +267 ms | +280 ms |
| `Application.focusChanged(True)` | +265 to +269 ms | +291 ms |
| `OnApplicationFocus(True)` | +271 to +277 ms | +317 ms |
| "window left for the thread exit to destroy" for the HUD and the cursor HUD | +277 to +285 ms | +330 and +332 ms |
| the library's result line | +281 to +292 ms | +337 ms |

So for 259 to 280 ms after the quit line neither the library nor the test
plugin logs a line, and the logs do not show what the overlay thread did in
that time. The second stage begins 250 to 253 ms after the quit line (computed
from the start of the wait and the 250 ms of the first stage; no line marks
it); the first focus signal follows 8 to 16 ms after that in the main-menu
sessions and 28 ms in the raid. The "window left" lines of the two HUD
windows come 5 to 15 ms after the last signal, and the thread ends 3 to 7 ms
after the last of them. There is no such line for the panel, which was
closed the normal way. The managed stack that the test plugin logs with
each signal has `WebOverlay.OverlayHost.PeekMessage`, `waitForEnd`,
`WaitForEndAtQuit`, `WebOverlayPlugin.stop`, `onQuitting` and
`Application.Internal_ApplicationQuit` below the script handler: the signals
are raised from inside the library's handler for `Application.quitting`,
before the test plugin's own handler for it runs. The logs do not show which
window messages were delivered or which window procedure ran. The library's
own lines "a HUD asked for the keyboard focus and was refused" (6 and 9 of
them before the quit in two sessions) follow the driver's presses and are
not focus signals.

The order fits an overlay thread that was blocked while closing the panel
until the game's thread let sent messages in. That is an inference, from the
order, from the hangs of the same layouts without the wait (5 of 5 sessions
with the stopping rule alone, 3 of 3 with 1.13.0) and from the desk probe,
whose results are not part of this account; no log line states it. In all 7
sessions the thread was still alive after the 250 ms of the first stage and
the focus signals came only after the second stage had begun; the same held
in the 5 sessions of this kind with the early build. So here no focus signal was
logged during the plain `Thread.Join` of the first stage. The code alone does
not guarantee that: it depends on the runtime and on the thread's
apartment, and at the desk the `Thread.Join` of an STA thread does deliver
sent messages, which is why the desk probe asserts that its stand-in thread
is MTA. The second stage also ran in two sessions without a result line: the
one with default logging, which showed the same three callbacks, and the one
with the sleeping thread, where it ran to the bound and no focus callback was
logged. So the callbacks do not come with every second stage; they were
logged in the 8 sessions with the final sources in which the mod had
disposed early, and not in the one in which the thread slept.

*Default logging.* Every other session with the wait ran with `Diagnostics >
Log cursor state` on, which also makes the library query the input state
before the wait. One session ran the early-disposal layout of the
panel-last case with the setting at its default, off. The game ended by itself.
The library wrote no line about the quit, as designed. The test plugin's own
lines show the same course: three focus signals 284, 286 and 294 ms after its
line "disposing 3 overlays at OnApplicationQuit", with the stacks of the
second stage as above, and its `Application.quitting` line 306 ms after that
line and 311 ms after `OnApplicationQuit`, where the sessions of builds
without a wait show 18 to 43 ms.

*The wait that ran out.* The test plugin put the overlay thread to sleep for
15 s, a `Thread.Sleep` inside an action posted to that thread, 1.1 s before
the quit. With the final sources the Warning "the overlay thread was still
running 2000 ms after the quit was announced; the game may not close by
itself." was logged 2002 ms after the quit line, followed by the Info line
"input state at the give-up". The test plugin's `Application.quitting` line
came 2003 ms, `OnDisable` 2479 ms and `OnDestroy` 2486 ms after the quit line.
A thread abort ended the sleep 3134 ms after the quit line and the game
ended. The test plugin's line calls it the runtime's thread abort; the
library aborts no thread, so the abort is taken to be the runtime's
shutdown, which is not logged as such. No focus signal was logged during
this quit. The same sleep in the other builds, one session each: without the
wait the abort came about 1.1 s after the quit line with the stopping rule
and 1.2 s after `Application.wantsToQuit` with 1.13.0; with the early build
of the wait about 3.1 s after the quit line. It came 0.63 to 0.65 s after
`OnDestroy` in three of these sessions and 0.74 s after it in the fourth. So
the wait moved the abort by about two seconds in these sessions (one run per
build). The game ended in all four,
with and without the wait: this case ended because a thread abort can end a
managed sleep, so it shows what the give-up looks like and says nothing in
favour of the wait. The library's own catch for the thread abort in
`OverlayHost.run` writes no line, so the game test does not show whether that
catch was reached; what it shows is the test plugin's line that the sleep
was ended by a thread abort. A thread blocked in native code that the game's
thread cannot free, for example inside a browser call, was not run; there
the wait would give up the same way and the process could stay, which is
what the Warning says.

*The raid.* One quit from inside a raid was run with overlays and one without,
and a pair with the early build. With the final sources and overlays the game
ended, second stage after 335 ms with 28 wake-ups, `OnDisable` 1587 ms after
the quit line. After `Application.wantsToQuit` its log holds 4
"NullReferenceException" error lines and 1 "Destroying object multiple
times"; the session without any overlay in the process holds 10 and 1. None
of the 14 stacks has a frame of the library or of the test plugin: 12 end in
the game's own destruction of the raid's player and 2, in the session
without overlays, in another mod's bot component being disabled. The 2 lines
"Destroying object multiple times" carry no stack. The errors appear with
and without overlays, and more of them without. The early build's raid pair
shows the same: 4 and 1 with early disposal, 3 and 1 with disposal in
`OnDestroy` and no focus signal. In the session without overlays the library
logs its quit line and nothing about the overlay thread, and the test
plugin's `Application.quitting` line carries the same millisecond. That the
player was alive and the raid timer running at the quit with overlays is
from a status file read 18 s before it.

*Other observations.* In none of the 14 sessions with the final sources is
there a library line of level Error or Warning, except the one Warning of
the sleeping thread. In the main menu, in the 11 sessions other than that
one, the log holds no line of level Error, Warning or Fatal after
`Application.wantsToQuit`, in the 7 sessions with the second stage as in the
4 where the first stage sufficed. So the focus callbacks during the second
stage left no error in the log. For the raid sessions see above. After the
sessions the mouse state of the second machine was read twice: clip
rectangle the whole screen, cursor showing, left button up, no game process.

*The library's own lines at a quit* (diagnostics on, final sources). Where
the first stage sufficed, in this order: "the game announced the quit
(Application.quitting); stopped already=False; fg=... active=... focus=...
capture=... game=... mine=..."; one "overlay '<title>': window left for the
thread exit to destroy." per open window; "the overlay thread's teardown took
14 ms (stopping=True)."; "the overlay thread ended 18 ms after the quit was
announced."; and about half a second later "the plugin is being destroyed
(OnDestroy); stopped already=True; ... mine=none." The teardown line reads
11, 14, 7 and 4 ms in the 4 sessions. Where the second stage was needed (all
7 sessions): the quit line, then no line from the library for about a
quarter of a second, then the "window left" lines of the two HUDs, "the
overlay thread's teardown took 0 ms (stopping=True)." and the result line
with the stage and the number of wake-ups for a message. The teardown itself
took 0 ms in all 7: the time went into the close that the mod had asked for
before the quit was announced, not into the teardown. With the thread asleep
there is no teardown line, only the Warning and the Info line "input state
at the give-up". With no overlay there is the quit line and the destroy line
only. With diagnostics off, the default, none of these lines is written
except the Warning. The released 1.13.0 writes none of them (its only
library line after the quit in the twelve logs is a Warning about an aborted
action, a different line).

*How the wait relates to simpler designs.* Two simpler designs were
considered: a wait that pumps and dispatches in `OnDestroy`, and leaving the
windows alone. The library does the second in substance since the stopping
rule: once the stop is announced the windows are left to the thread exit.
With the build that has the stopping rule and no wait, the game still hung
in 5 of 5 sessions in which the mod disposed its overlays before the quit
was announced: the library was not yet stopping when those windows were
closed, so the rule to leave the windows did not apply to them. The wait
differs from the first design. It runs at `Application.quitting`, which
comes before `OnDestroy`; it first joins for 250 ms without touching
messages; after that it only lets sent messages be delivered, dispatches no
posted message and is bounded at 2 s. A wait that pumps and dispatches in
`OnDestroy` was not one of the builds tested. A side
effect of the wait is that the game's own window procedure runs inside the
quit event, which scripts see as the focus callbacks above (the test plugin
logged them; other mods' scripts get the same Unity callbacks and were not
observed). What they do with them was not tested beyond the plugins loaded
here, where the log shows no error. The bound of 2 s only stops the
wait. It ends no hang by itself: a thread that the game's thread cannot free
may still keep the process alive, which is what the Warning says.

*Limits of the quit test.*

- No other mod's overlay was run. All overlays were the test plugin's;
  about 40 other plugins were loaded and created no overlay, and the
  library's demo plugin was loaded in many sessions and created none in
  the logged ones.
- 1.13.0 hung only in layouts with a framed panel that had been shown in
  front of the game. With two HUDs and no panel the released version ended
  by itself in 3 sessions of 3, in one of them with the mod leaving its
  overlays to the library's shutdown. Three sessions do not show that this set
  cannot hang. What made an overlay window need the game's thread in a session
  where it hung is not known. In the quit sessions the foreground window was the
  game or the panel; the cursor HUD appears at most as the capture window, in 5
  sessions.
- The cause of the hang was not observed. No stack of a hung process was
  taken and no debugger was attached; the managed stacks above come from
  sessions of the working final sources. The mechanism, an overlay thread
  blocked in a window call that needs the game's thread while the game's
  thread waits for the overlay thread, is consistent with the order of the
  logged signals and with the desk probe, and it rests on the stacks in a
  player's report. Two observations it does not explain: why the creation
  order of the panel decides between hang and no hang, and why the outcome
  followed the layout in every counted session (5 of 5 and 5 of 5 hung, 3 of 3
  ended with two HUDs and no panel). A dependence on timing was not tested.
- Sessions per case with the final sources: early disposal in the main menu 7
  sessions, in four variants (panel last with disposal in `OnApplicationQuit`
  3, one of them with default logging; panel first with `WM_CLOSE` 1;
  `Dispose()` and quit in one frame 1; panel first with the driver pressing
  2, in one of them the button down at the quit), the panel in front with
  disposal in `OnDestroy` 2, two HUDs without a panel 2 (one never disposed,
  one after pointer runs), every other case once. No case was repeated
  often enough to rule out a rare failure. The layouts that hung did so in every
  counted session (1.13.0 5 of 5; the stopping rule with early disposal 5 of 5).
- All sessions with the wait but one ran with the diagnostics setting on.
- Not run: a healthy teardown that is merely slow (more than 250 ms) without
  early disposal; a thread blocked in native code that the game's thread
  cannot free; the plugin destroyed without a quit; a quit by the game's own
  exit button, by Alt+F4, at the end of a session or by a crash (the quits
  were `Application.Quit` through the test bridge, `WM_CLOSE` posted to the
  game window, and `Dispose()` plus `Application.Quit()` in one frame); a
  panel alone; other numbers of overlays; a raid on a second map.
- One machine: a second machine driven remotely, 1920 x 1080 at 60 Hz, one
  WebView2 runtime (158.0.4370.61), one Windows build (26300), SPT 4.1.6,
  engine 2022.3.43, 44 or 45 plugins loaded.
- The wait is this library's own design, not a wait that pumps and dispatches
  in `OnDestroy`; leaving the windows once the stop is announced is in
  substance a second line of defence that a player's report proposed. The wait
  lets the game's window procedure run inside the quit event; what other
  mods' scripts do with the focus callbacks they then get was not tested
  beyond the mods loaded here (no error in the log).

### Image cursors over an interactive HUD

*Setup.* The test plugin's cursor HUD is one interactive HUD of 1200 x 400 px
at the top left of the main menu, with a page that has three regions: image
cursor A (32 x 32, hotspot 2,2), image cursor B (hotspot 7,6) and a plain
region that wants the arrow. A driver program moves the real system pointer
in a seeded random walk over the regions and presses the left button; it
reads the system cursor every 1.3 to 1.5 ms on average, the longest gap being
3.6 ms. The walks of the first three tables and their text last 150 s,
except two of 90 s; the five walks of the last table ended after 7 to 13 s,
when their target window went away at a quit. There
are two kinds of walk. The "standard" walk presses on 1 in 12 ticks of 16 ms
over an image region and holds 3 to 24 ticks; the "dense" walk presses on 1
in 4 ticks and holds 2 to 6 ticks. The interval between region changes (20 to
400 ms) is the same in both, and a dense walk changes region sooner because
its holds are shorter. The frame rate was 60 frames per second unless marked.
That figure rests on the notes of the run; what the logs show is that the
test bridge's idle throttle was switched off at the start of each logged
session.

*Definitions.* A sample is settled 120 ms after the last region change, press
or release. A wrong stretch is a run of consecutive wrong samples over all
samples, labelled by the kind of its first sample; it may pass through
several wrong states. While a settled sample is wrong the driver keeps the
pointer inside its current region for up to 12 s, still moving it a few
pixels every 16 ms, so a stuck state shows as a stretch of about 12.1 to
12.2 s. That is "at least 12 s": the cap is the driver's and the true length
is unknown. The figures below are about settled samples unless a sentence
says otherwise, and about pointer walks at 60 frames per second with a
running overlay. Two earlier walks, one with a sampler that ran at 14 ms and
one with the game throttled to 5 frames per second, are not used.

*The released 1.13.0.* Two walks of 150 s, standard, the same seed:

| | first walk | second walk |
|---|---|---|
| settled samples that match | 50.86 % | 22202 of 42751 (51.93 %) |
| settled samples with the arrow where an image cursor is wanted | 6360 | 5039 |
| stretches of 150 ms or more with the arrow for an image | 27 | 24 |
| longest stretch with the arrow for an image (driver's summary) | 2512.2 ms | 2386.7 ms |
| samples with a NULL cursor handle (of them settled) | 89 (34) | 105 (39) |
| longest NULL reading | 2.6 ms | 2.6 ms |
| wrong stretches of 500 ms or more / of 150 to 499 ms | 19 / 164 | 18 / 167 |
| longest wrong stretch | 2639.5 ms | 2652.9 ms |

The two walks agree. Of the wrong stretches of 150 ms or more, most begin
with the other image cursor (119 of 183 in the first walk, 131 of 185 in the
second), fewer with the arrow, some with a custom cursor that the driver
could not identify. The longest stretch of each walk is of that unidentified
kind (2639.5 and 2652.9 ms); in the second walk the arrow run of 2386.7 ms
is the end of that 2652.9 ms stretch, so the arrow was shown for 2.4 s at
the end of a wrong stretch that began with an unidentified cursor. One
stretch of the first walk begins with a NULL handle. The longest one that
begins with the arrow lasts 2512.2 ms in the first walk and 1904.1 ms in the
second, by the driver's list of stretches (the summary counts runs of arrow
samples wherever they lie, so its 2386.7 ms lies inside a stretch labelled
by its first sample). The longest that begins with an
identified image cursor where the other is wanted lasts 1712.0 ms and
863.5 ms. No wrong stretch of either walk exceeds 2.7 s. A NULL reading
lasts at most 2.6 ms, less than one frame; whether a frame was drawn without
a cursor was not observed. Every NULL reading also had the cursor's showing
flag clear (the driver's two counters agree in every walk). 1.13.0 has no
counter of freed handles, so its share of freed handles cannot be compared
with any figure from outside this test. A third
walk with 1.13.0, 90 s with the game throttled to 5 frames per second,
matched in 39.00 % of the settled samples, had a longest wrong stretch of
1697.1 ms and 64 samples without a cursor; it cannot be compared with the
walks at 60 frames per second.

*The newer builds with the recovery off* (9 walks). The build with the
stopping rule and the final sources, standard and dense walks. The number
names the game process; walks with the same number ran in one process.

| build | game process | seed, walk | wrong stretches of 500 ms or more | longest |
|---|---|---|---|---|
| stopping rule | 1 | 1, standard | 2 | 12144.2 ms |
| stopping rule | 2 | 1, standard | 0 | 82.4 ms |
| stopping rule | 3 | 1, dense | 1 | 12140.1 ms |
| stopping rule | 6 | 3, dense | 5 | 12175.4 ms |
| stopping rule | 7 | 3, dense | 2 | 12132.7 ms |
| stopping rule | 7 | 4, dense | 4 | 12224.0 ms |
| final | 8 | 5, dense | 0 | 96.9 ms |
| final | 8 | 3, dense | 2 | 12146.3 ms |
| final | 8 | 4, dense | 0 | 97.1 ms |

There were 16 stretches of 500 ms or more in 6 of the 9 walks; 3 walks show
none. 15 of the 16 last 12.13 to 12.22 s, the driver's cap; the sixteenth was
still open when the walk ended, after 10.1 s. In all 16 the first sample
shows an image cursor: 12 times over the plain region where the arrow is
wanted, 4 times where the other image is wanted. 10 of the 16 pass through
both states, and no sample inside any of the 16 shows the arrow. The pointer
was not at rest during them: the driver's small movements inside the region
did not clear the state, and the stretch ended when the walk moved to
another region. There is no wrong stretch of 150 to 499 ms in these nine
walks. The state does not follow from the seed: the same build, seed and walk
was stuck in one game process and clean in another (stopping rule, seed 1,
standard: two stretches in process 1, none in process 2), and seed 3 dense
gave 5, 2 and 2 stretches.

*The newer builds with the recovery on, the default* (7 walks at 60 frames
per second, 1 at 5). The build with the stopping rule, the early build of
the wait and the final sources (for the two walks without a log the recovery
setting rests on the run's folder name and the notes):

| build | game process | seed, walk | 500 ms or more | 150 to 499 ms | longest | nudges logged |
|---|---|---|---|---|---|---|
| stopping rule | no log | 1, standard | 0 | 0 | 80.6 ms | no log |
| stopping rule | 4 | 1, dense | 0 | 2 (161.5, 181.7 ms) | 181.7 ms | 8 |
| early build of the wait | 5 | 1, standard | 0 | 0 | 76.9 ms | 0 |
| stopping rule | 7 | 3, dense | 0 | 0 | 146.8 ms | 6 |
| stopping rule | 7 | 4, dense | 0 | 0 | 98.1 ms | 0 |
| final | 8 | 1, standard, default settings | 0 | 0 | 64.4 ms | 0 |
| final | 8 | 3, dense | 0 | 1 (291.3 ms) | 291.3 ms | 5 |
| stopping rule, game throttled to 5 frames per second | no log | 1, standard, 90 s | 2 | - | 680.6 ms | no log |

At 60 frames per second there was no wrong stretch of 500 ms or more in the
7 walks, and 3 of 150 to 499 ms (two in the second row, one in the seventh),
each beginning with one image where the other is wanted and continuing with
an image over the plain region. Walks with the same seed and walk in one game
process: seed 3 dense with the recovery off (2 stretches) and on (none of 500
ms or more) in process 8, and in process 7 seed 3 off (2 stretches) against
on (none) and seed 4 off (4) against on (none). In separate game processes:
seed 1 dense off (1 stretch, process 3) and on (none, process 4). The only
seed that was clean with the recovery off and has no walk with it on is seed
5. Nudges also happen in a walk with no wrong stretch of 150 ms or more (6 in
the walk of process 7 with seed 3). At 5 frames per second two wrong
stretches reached 500 ms or more, the longest 680.6 ms, and 70 settled
samples showed the arrow for an image (longest 174.2 ms).

Settled match with the final sources: 44600 of 44600 (100.00 %) over 263
presses with the recovery on and default settings; 100.00 % over 625 presses
with it off, seed 5; 24148 of 40302 (59.92 %) over 532 presses with it off,
seed 3; 28269 of 28395 (99.56 %) over 640 presses with it on, seed 3; 100.00 %
over 656 presses with it off, seed 4.

In the walk with the recovery on and seed 3 the library logged five lines
"the browser has named a freed cursor for N ms; sending a mouse move outside
the page and back (attempt 1 of 3). The page sees a mouseleave and a
mouseenter." with N = 112, 112, 116, 265 and 114. The 291.3 ms stretch
(wanted image A, shown image B; a chain of two wrong states) ran from
14:24:32.388 to 14:24:32.679. A nudge was logged at 14:24:32.679, 500 ms
after the previous one, which is the library's minimum spacing between two
nudges of one window and its retry delay (`StuckRetryMilliseconds = 500`; a
nudge needs the freed name to have lasted `StuckPersistMilliseconds = 100`;
at most `StuckMaxNudges = 3` attempts per record). That this nudge ended the
stretch fits the times: the log line and the cursor change fall in the same
millisecond, and the driver's clock and the log's are aligned to a few
milliseconds. It is not proven. It shows the cost of the spacing: a second
stuck state right after a nudge waits for the retry.

*Counters of the final sources.* The library logs "cursor HUD library
counters"; each line counts since its HUD was created.

| walk | cursorChanges | cursorCopiesShown | cursorFreedNames | cursorNudges |
|---|---|---|---|---|
| seed 1, standard, recovery on | 830 | 0 | 5 | 0 |
| seed 5, dense, recovery off | 1700 | 0 | 17 | 0 |
| seed 3, dense, recovery off, after the walk above on the same HUD | 3254 in all | 1459 in all | 1509 in all | 0 |
| seed 3, dense, recovery on | 1796 | 45 | 93 | 5 |
| seed 4, dense, recovery off | 1432 | 0 | 47 | 0 |

The third row is cumulative: that walk alone is about 1554 changes, 1459
copies shown and 1492 freed names. With the stopping rule and the recovery
off, one dense walk showed 3664 copies and counted 3721 freed names; its
other counters are not carried here.

*Across the newer builds.* In the 16 pointer walks at 60 frames per second
with the stopping-rule build, the early build of the wait or the final
sources (the final sources in 5 of them) there is no settled sample with the
arrow where an image cursor is wanted and no sample with a NULL cursor
handle; with 1.13.0 the settled arrow samples were 6360 and 5039 and the
NULL samples 89 and 105. The arrow for an image still appears in unsettled
readings: 166 to 366 such stretches per walk, the longest 34.1 to 35.7 ms,
about two frames right after the pointer enters an image region. This is not
said of the throttled walk or of readings taken while a HUD was being
disposed at a quit.

What differs between the builds: the arrow instead of an image for seconds,
and the NULL readings, appear with 1.13.0 only. An image cursor that stays
where another cursor is wanted appears in all builds: for up to 1.7 s as an
identified image cursor in the 150 s walks with 1.13.0 (up to 2.7 s if the
cursors that the driver could not identify are counted), until the driver's
12 s hold ended with the newer builds when the recovery is off, and for at
most 291 ms in the seven walks at 60 frames per second with the recovery on.
When the browser names a cursor image it has already freed, the newer
builds (from the source) keep that image if it is still the cursor on
screen; otherwise they show the library's own copy of it, taken when the
image was announced, provided the copy belongs to that same handle, and fall
back to the arrow only when there is no such copy. They also no longer clear
the cursor to NULL before setting it. The walks with the recovery off
measure the newer cursor code without the recovery: the wrong image stayed
in 6 of 9 of them. Which single change removed the arrow and the NULL
readings was not isolated in the game: the newer builds differ from 1.13.0
in several cursor changes at once, and only the recovery has its own
switch.

*Short walks with the button held, each ended by a quit* (5 walks). These
are the driver walks of five quit sessions, on the same cursor HUD, seed 1,
planned for 120 s and ended by the driver's guard when its target window no
longer existed. The
first and the third press on 1 in 3 ticks and hold 30 to 40 ticks; the
others press on 1 in 2 ticks with holds that the driver caps at 0.7 s. The
button is down most of the time, as in a drag. The recovery was on in the
three newer-build walks; 1.13.0 does not have it. The figures include the
last fraction of a second after the quit began.

| build | length | settled samples that match | settled samples with the arrow for an image | longest arrow for an image | wrong stretches of 500 ms or more | longest wrong stretch |
|---|---|---|---|---|---|---|
| 1.13.0 | 12.3 s | 300 of 5944 (5.05 %) | 3699 | 3758.0 ms | 7 | 4353.0 ms |
| 1.13.0 | 7.5 s | 683 of 4212 (16.22 %) | 2319 | 2909.7 ms | 5 | 2909.7 ms |
| stopping rule | 12.8 s | 6231 of 6231 (100.00 %) | 0 | 29.7 ms | 0 | 54.1 ms |
| final | 7.6 s | 3825 of 3825 (100.00 %) | 0 | 33.2 ms | 0 | 63.4 ms |
| final | 7.0 s | 3438 of 3438 (100.00 %) | 0 | 27.2 ms | 0 | 52.8 ms |

With the button held 1.13.0 showed a wrong cursor for most of the walk: in
the first walk seven wrong stretches of 0.58 to 4.35 s before the quit began;
in the second five of 0.72 to 2.91 s, four of them before the quit began and
the fifth (0.72 s) ending 20 ms after the first quit signal. The newer builds
matched in every settled sample. NULL readings: none in the second 1.13.0
walk, one (unsettled) in the first. These are short single walks, two with
1.13.0 and three with newer builds (one with the stopping rule, two with the
final sources), and each pair differs in the build and in the recovery. The
build of the stopping-rule walk is tied to it by the notes of the run and the
test plugin's ready line, not by a hash. Of the three newer-build walks, one
had the HUD disposed early by the test plugin (final sources, the first
final row), one had it never disposed (the second final row) and one had it
disposed in `OnDestroy` (stopping rule). Not counted here: two more driver
walks of quits with early disposal (one with the early build, one with the
final sources, each with one wrong stretch, of 223 and 237 ms, beginning
0.1 s after the quit began; the final-sources one differs from the walk in
the table in shorter holds and in the button being up at the quit) and the
walk in which the game hung (with the stopping rule: a single wrong stretch
of 17.2 s from the quit on).

*Limits of the cursor test.*

- One fixed interactive HUD in the main menu, a test page with two image
  cursors and the arrow, a driver instead of a hand, the left button only.
  150 s per walk at 60 frames per second, except five short walks of 7 to
  13 s ended at a quit (three more short quit walks are not used) and two
  walks of 90 s at 5 frames per second, one with 1.13.0 and one with the
  stopping rule. Two earlier walks are not used. Not
  run: hiding and showing the HUD or switching its click-through during a
  walk, or closing and reopening a window while the cursor is stuck; a third
  image cursor; system cursors other than the arrow; a framed panel; a raid;
  a page that reacts to `mouseleave` and `mouseenter`, of which each nudge
  of the recovery sends the page one each.
- The recovery was on in 7 walks of 150 s at 60 frames per second (for one
  of them the setting rests on notes) and in the 3 short newer-build walks.
  None of the 7 had a wrong stretch of 500 ms or more; two had stretches of
  150 to 499 ms (three in all, the longest 291 ms). The stuck state it is
  for appeared in 6 of 9 walks with it off. Seven walks are a small sample.
  At 5 frames per second one walk with it on, by the notes of the run, had two
  wrong stretches of 500 ms or more.
- Why the browser frees cursor handles it still names is not known.
- The measured HUD was the test plugin's cursor HUD, not the demo's card.
- The arrow for an image lasted up to 2.5 s in the two 150 s walks with
  1.13.0 and up to 3.8 s in a short walk with the button held; those lengths
  depend on the walk. An arrow for 5.9 to 12.2 s, as a player reported, was
  not reproduced here. A missing pointer was seen as a reading, not as a
  drawn frame: with 1.13.0 the driver read cursor handle 0 with the showing
  flag clear 89 and 105 times in the two 150 s walks, each reading at most
  2.6 ms long, and not once in the 16 walks with the newer builds; whether a
  frame was drawn without a pointer was not observed. The measurements of
  cursor calls per session and the share of dead handles that a player
  took were not repeated: the driver reads the system cursor from outside,
  and 1.13.0 has no counter of freed handles. A player's own suggested
  design for the cursors was not built or run; the newer builds' own code was
  measured. Switching the HUD to click-through and back while a cursor was
  stuck was not tested.

### SPT 5.0

This is the account of the test of the 5.0 build: seven sessions on 2026-12-24
on one test machine, with builds from the sources that became 1.15.0, the
library's own test plugin ([tools/GameTest](../tools/GameTest/README.md)) and its demo.
No other mod's overlay was run. The builds of these seven logged 1.14.0; 1.15.0
is the first version number under which a 5.0 build is offered, and two later
sessions with the build that carries it have their own part below. The in-game
engine came after all of this and has its own parts at the end of this section,
starting with [what was measured before its code was
written](#the-in-game-engine-before-its-code-was-written). Every statement
before those parts is about these nine sessions and about nothing beyond them,
except where the list of what was not measured names later runs.

The game was client 1.3.5.1.48982, IL2CPP on Unity 6000.5.7f1, with BepInEx
6.0.0-be.94 on .NET 10.0.16, Direct3D11, display mode `FullScreenWindow`,
1920 x 1080, 120 frames per second in the menu, WebView2 runtime
159.0.4402.78. The game's main thread was managed thread 2, apartment state
STA.

#### Loading, overlays, cursor, log

- The library loaded, its driver component was registered with the game's
  runtime, and it logged "ready". No session has a warning or an error from the
  library. The game window was found during `Load` in every session, so the
  retry from the driver's `Update` was never needed.
- A framed panel and a transparent click-through HUD rendered in the main menu
  and in a raid (screenshots were taken). With a transparent overlay open, a
  windowed overlay needed a second browser, as on 4.1. The demo's page showed a
  live frame rate of 120.
- The test plugin's interactive cursor HUD was shown once in the menu, and its
  page loaded with `RecoverStuckCursor` applied. No cursor walk was run, so the
  [image cursor figures](#image-cursors-over-an-interactive-hud) of 4.1 are not
  confirmed for 5.0.
- The game's cursor event was resolved ("the game's cursor event was
  resolved.") and the game accepted the request. In a raid (factory, as PMC)
  the cursor was hidden and locked before the panel; with the panel shown the
  log said "cursor capture settled on free"; with the panel hidden it said
  "cursor capture settled on held by the game", and the cursor was hidden and
  locked again. There was no warning about a cursor left hidden but not
  captured.
- A log line written from the overlay thread arrived in the log.

#### The quit

The signals came in this order, all in one frame on the main thread:
`Application.wantsToQuit`, then `OnApplicationQuit` of components 3 to about
40 ms later (3 to 20 ms for the first of them), then `Application.quitting`, then `OnDestroy` 140 ms to 1.3 s after
that. The library reacts at `Application.quitting`, as on 4.1. The game process
ended by itself in all seven sessions.

In five sessions the consumer disposed nothing early, so the library closed the
overlays:

| where, what was open | overlay thread ended after the quit was announced |
|---|---|
| main menu, demo panel in front (earlier build, `Thread.Join` in the wait) | 22 ms |
| raid, HUD and panel open | 12 ms |
| main menu, HUD only | 4 ms |
| main menu, HUD only | 4 ms |
| one more quit, library diagnostics off | no figure |

The 22 ms run used the build from before the change described below; the others
used the changed build. No focus signal was logged during the wait in these
runs.

In the other two sessions the test plugin disposed its two overlays in its
`OnApplicationQuit`, with the panel in front of the game.

- *First run*, with a build that used `Thread.Join` in the wait. The log said
  the thread had ended 28 ms after the quit was announced, in the quiet stage.
  But the test plugin's stack trace showed `Application.focusChanged(True)`
  raised from inside `System.Threading.Thread.Join(Int32)` called by
  `OverlayHost.waitForEnd`. The reason: on .NET 10, `Thread.Join` on a thread in
  a single-threaded apartment lets Windows deliver the messages other threads
  sent to it, and the game's main thread is such a thread on 5.0. The quiet
  stage exists to deliver nothing. The 4.1 build keeps `Thread.Join` there; in
  the 4.1 tests no focus callback was logged during that stage.
- *The change*, for the 5.0 build only (`WebOverlay/OverlayHost.cs`, helper
  `endedWithin` under `#if SPT50`): the three places of the wait look at
  `Thread.IsAlive` and sleep one millisecond instead of calling `Thread.Join`.
- *The same run with the changed build.* The thread ended 283 ms after the quit
  was announced, in the stage that lets sent messages through, after 12
  wake-ups for a message. The focus signal now came from inside the
  `PeekMessage` of that stage, which is where it is meant to be let through.
  The process ended by itself. This was one run.

#### The library's thread and the game's runtime

Asked through `il2cpp_thread_current`, the main thread has a thread object of
the game's runtime and the overlay thread has none. In the one run that asked
both times, it had none before or after it called into the game. So the library's thread is not attached to the game's
runtime, and calling into the game did not attach it.

The test plugin called into the game from the overlay thread, and all of these
calls returned: `Time.frameCount`, `Application.unityVersion`,
`Screen.fullScreenMode`, `Cursor.visible`, `Camera.main` (null in the menu),
`GameObject.Find`, `new GameObject` followed by `Object.Destroy`, and 20000
reads of `Application.productName`. The game kept running and quit normally.
The whole list was run in two sessions, the first call alone in one more.

What that shows and what it does not: such a call did not end the process in
these runs. It does not show that it is safe. The runtime's collector stops and
scans only the threads it knows, so an object of the game that only this thread
holds is not protected.

#### The build with the version number 1.15.0

After the version number was raised, one more session loaded that build together
with the demo, whose dependency reads `>=1.15.0`, and the test plugin. All three
loaded, the HUD and the panel were shown in the main menu, the library logged no
warning and no error, and at the quit the overlay thread ended 15 ms after the
quit was announced. The game ended by itself. This session is not one of the
seven above.

A second session with that build ran the demo alone, without the test plugin,
in the main menu and in a raid on one map. Each of the demo's four overlays was
shown: the click-through HUD, the cube with its card and the glass panel from
the menu on, the framed panel in the raid only.

- In the menu, a click on the first button of the glass panel was logged by the
  plugin, and after a click on the third the page showed the answer of the
  request that takes three seconds. With the click-through forced by the hotkey
  the page showed the forced state and a click on the first button was not
  logged; the hotkey released it again.
- In the raid the cube's card showed heading, position and speed, fed from the
  main thread at about 180 messages a second. The framed panel freed the cursor
  and showed the frame rate.
- The player character was killed by a bot 37 seconds into the raid. The
  overlays stayed up on the screen that follows; there a click on the framed
  panel's button was logged, and the toggle key, pressed while the panel had
  the keyboard, closed it.
- The quit was sent from that screen with three overlays open. The overlay
  thread ended 23 ms after the quit was announced and the game ended by itself.
  The library and the demo logged no warning and no error.

Not looked at in that session: the image cursor on the glass panel's buttons,
and whether the mouse passes through the glass panel while the game holds it.

#### What was not measured on SPT 5.0

- Exclusive fullscreen and any display mode other than `FullScreenWindow`.
  The sessions of the in-game engine ran exclusive fullscreen later; there the
  window test consumer declined with its own message.
- Display scaling other than 100 %, more than one monitor.
- Image cursors: no cursor walk, no figures.
- The mouse passing through an interactive overlay while the game holds it
  (`ClickThroughWhileGameHoldsMouse`): such an overlay was open in a raid, and
  no input was sent through it.
- The fault tests of [FAULT-TESTS.md](FAULT-TESTS.md) (a stalled overlay
  thread, a killed browser and so on). .NET 10 has no thread abort, so the 4.1
  outcome in which the runtime's thread abort ends a stalled sleep is not
  expected there; what happens instead was not measured.
- Multiplayer setups of any kind.
- Any consumer mod other than the library's own demo and test plugin.
- The window engine's changes of 1.16.0 in this game. The probe ran most of them
  outside the game against the 4.1 build (what it did not cover is listed after
  the tables of [FAULT-TESTS.md](FAULT-TESTS.md)); the tenth, eleventh and
  twelfth sessions of the in-game engine each opened and closed the window demo
  panel once, the eleventh and twelfth also clicked its button, and none of them
  set out to exercise them.

#### The in-game engine, before its code was written

Measured on 2026-12-24 with probe plugins, not with the library, on the
released SPT 5.0.0 and on the same machine as the sessions of the next part.
One session each, unless said otherwise.

1. **The shop conflict.** With a browser view made first and nothing else
   done, a click on the shop's menu button made SPT's setup throw, because the
   browser was already running, and the shop did not open. In a further
   attempt the shop's page failed on the server's certificate, so the shop
   needs the setting SPT tries to make.
2. **Messages.** The browser's post function and its `vuplexmessage` event
   carried the library's channel envelopes both ways: 100 requests and replies,
   median 8.33 ms, none wrong or lost.
3. **The shop step.** `PatchPrefix()` called by reflection before any view
   returned, `_applied` was true and no browser process ran. Seven views were
   then made, and the shop opened with its content afterwards, with no
   exception in the log.
4. **A script before the page's.** The browser's own page-load scripts ran
   after the page's inline script. A DevTools registration on a new view was
   missing in its first document and there in the second; with one
   `about:blank` load before registering, the first document after it had it.
5. **Script results** are string conversions: `"text"` gave `text`, an object
   `[object Object]`, an array `1,2`, `undefined` gave `undefined`, a throw
   `Error: xx`.
6. **Resize** from 640 x 360 to 800 x 500: the page saw the new size, the
   texture object stayed the same, and a material made before kept showing it.
7. **Drawing a page on a canvas.** A `RawImage` showed it upside down; flipped,
   upright but darker. The browser's canvas component around an existing view
   showed it upright, in the page's colours and see-through where the page is,
   and passed a click and typed keys to the page in the menu.
8. **The input lock in a raid** (Factory). The interface's event system was
   absent until it was switched on. `Add` put the probe's node into the
   input tree after the player's input owner and the interface's root. With it
   there, Tab did not open the inventory and typed keys reached the page; after
   it was removed, Tab opened the inventory again. A click on the component's
   item arrived.
9. **A page on an object in the world** showed upright on two quads, the
   transparent one see-through. It goes through the game's post-processing and
   looked blurred and darkened. A ray from the camera's position hit the
   player's own head collider first.
10. **Pointer and keys through the browser's interface,** on a view with no
    canvas component: click, pointer move, button down and up (right button
    included) arrived at the right pixel. A normalized scroll of 0.1 arrived as
    a wheel `deltaY` of 30 on a page 360 pixels high. Single keys and key
    names arrived as keydown and keyup and edited a field (for `B` the field
    got `B` while the event's `key` read `b`).
11. **Stopping a navigation.** A page that sent itself to another address, by
    script or by a clicked link, was replaced in all four cases although
    `StopLoad` was called from the load start or the address report and
    returned without error. The load start and the address report arrived in
    the same frame. Loading the first page again brought it back. For a page
    loaded with `LoadHtml` the view's address was empty.
12. **Popups.** With popups set to be reported only, `window.open` returned
    null and a `target="_blank"` link opened nothing; one request was reported
    for each, and the number of browser processes did not change.
13. **A full-screen HUD** (1920 x 1080, transparent, its graphic no pointer
    target): a click on the menu under it reached the game. The page's
    `requestAnimationFrame` ran 60 times a second while the game drew 120. It
    stayed, sharp, from the menu into a raid, where Tab opened the inventory as
    usual. In the menu the frame rate stayed at its cap of 120; in the raid a
    frame took 4.87 ms with it, 4.95 ms with one more animating page of
    1200 x 800 and 5.23 ms with three more.

#### The in-game engine, in the running game

Eighteen sessions on 2026-12-24 and 2026-12-25 on one
machine: SPT 5.0.0, display scaling 100 %, one monitor, with the library's own
test plugin ([tools/GameTest](../tools/GameTest/README.md)). Other mods were
loaded in some sessions; none of their overlays or interfaces was opened or
used. In the raid of the thirteenth session one of them drew its minimap in a
corner of the picture; it was not operated. The first five ran in borderless fullscreen at
1920 x 1080; the sixth, seventh and eighth also in exclusive fullscreen; the
ninth in borderless again; in the tenth to the eighteenth the test plugin logged
borderless fullscreen at start (`fullscreen mode FullScreenWindow`) and the
mode was not changed.
Besides SPT's own plugins and the library's, fourteen other plugins were loaded
in the ninth to the eighteenth sessions and three in the seventh and eighth, read from
their logs; of these only the test bridge, which
drives the sessions, was used. Each line below is one run unless said
otherwise.

Which build ran when:

- The first three ran the builds up to the engine as first committed: the first
  the code as first put together, the second and third after the changes that
  followed.
- The fourth added the reworked error path of the shop setup, the stacking by
  order of creation and comments.
- The fifth added the download block.
- The sixth ran the library as committed in 619f686, with the test plugin's
  commands for that session. Against the fifth session's build it differs in
  the wording of two warnings (`AllowDownloads`, and the page script warning),
  in the shop setup's error handling (the warning about a browser that runs
  without the setup is left out once the library has called the setup itself;
  no run reached that branch) and in comments.
- The seventh ran in two parts, on 619f686 with further changes that were not
  committed: the panel placement rule, the permission orders and their faster
  repeat, and several warnings in the first part; the warning for a renderer
  that ends on an overlay without a page was run in the second.
- The eighth, a short one, ran the library and the test plugin as committed in
  661949d. Against the build of the seventh session's second part the
  library's code differs only in the text of one XML documentation comment
  (`InGameApi.cs`).
- The ninth ran the library and the test plugin as committed in d683867.
  Against 661949d the library's code differs in the text of one more XML
  documentation comment (`InGameOverlays.cs`) and in one added warning, for
  the case that no shop assembly of SPT is loaded (`InGameHost.cs`), a branch
  no run reached. The test plugin differs in the entry `Create HUD in Load`.
  Up to 69818d7, what followed d683867 changed documents only.
- The tenth ran the library, the test plugin and the demo built from 69818d7
  with the changes made after it, not committed at that time. Its second start
  ran a second demo build, with another placement of the demo's screen.
- The eleventh, a short control run, ran the library, the test plugin and the
  demo built from 69818d7 with the changes made after it up to the third round,
  not committed at that time. The tenth ran the build from before the third round
  of changes, the eleventh the code of the third round. The eleventh session's
  library build differs from the committed code in the address formatter only,
  and nothing in that session printed a file path through the formatter.
  A round is one batch of the changes made after a review; the numbers only
  give their order.
- The twelfth ran the library, the test plugin and the demo built from the code
  as it was committed afterwards. The two sessions of the 4.1 build in the SPT
  4.1 game are not in this list or in the table below; their files and hashes
  are in their own record, after that of the eighteenth session.
- The thirteenth ran the library, the test plugin and the demo built from
  dd06935, the commit of that code.
- The fourteenth to the eighteenth ran builds of the working tree on top of
  `bdce308`, the commit the regression review read, none of them committed at
  that time: the fourteenth the library after the second round of the changes
  that followed that review, the fifteenth after the fourth round, the sixteenth
  after the fifth, the seventeenth after the first part of the sixth, and the
  eighteenth the library and the test plugin built from the code as it was
  committed afterwards. The fourteenth to the seventeenth ran one test plugin
  file. The demo was not installed in these five sessions.
- A library hash depends on the commit it was built from, so a build from a
  later commit that changes documents only has another hash for the same code.

The sessions with build hashes (SHA-256 of the files in the game folder, first
20 hex digits). Sessions six to nine ran EFT 1.3.5.1 (build 48982), Unity
6000.5.7f1, Direct3D 11, one 1920 x 1080 display at 60 Hz, with a test
profile:

| Session | `Anvil-WebOverlay.dll` | `Anvil-WebOverlayGameTest.dll` | Source state |
|---|---|---|---|
| sixth | `57e318ab271f070f947c` | `3f811d30d4b128654f74` | 619f686, test plugin with the sixth session's commands |
| seventh, first part | `b772ee4dbd0c6a28e7a4` | `9ead59d94165cdee05fe` | 619f686 plus the first set of changes, uncommitted |
| seventh, second part | `8597750451c769ae9318` | `5ad84c990c302cda9f6f` | 619f686 plus both sets of changes, uncommitted |
| eighth | `1d6bdc9e900579ed01a7` | `e90aafdbdc706fb39715` | 661949d |
| ninth | `260b962daa6bfc805836` | `be4bd033f38c07c0154e` | d683867; the second start ran the template built as a plugin (`bfdb00b97df3010f4151`) in place of the test plugin |
| tenth | `fe89652360258e673337` | `4954601afd841bb58630` | 69818d7 plus the changes made after it, uncommitted; the demo was `2a21559d639c0d43daa2` in the first start and `a36e162fd1e51da74371` in the second |
| eleventh | `0043cea6b665ac2d5765` | `b408d2f7bd7b76d7a4d2` | 69818d7 plus the changes made after it up to the third round, uncommitted; the demo was `9099162a9b72ef435631` |
| twelfth | `03a1c8c80f23a7b6011f` | `77f8ee1db1b1aeb5c542` | the committed code (69818d7 plus the changes made after it), uncommitted at that time; the demo was `5624fc7da379b9c9f141` |
| thirteenth | `efec5c140f7f2d3110b4` | `77211f79a3c9c032105e` | dd06935; the demo was `e342ebf7eea5461b839d` |
| fourteenth | `3ba9827dd71b56b72820` | `baf9fcc186533abc2c5d` | bdce308 plus the changes of the first two rounds after the regression review, uncommitted |
| fifteenth | `e738ee2acd0bceee8000` | `baf9fcc186533abc2c5d` | bdce308 plus the changes up to the fourth round, uncommitted |
| sixteenth | `6ee39afed31e3eee6061` | `baf9fcc186533abc2c5d` | bdce308 plus the changes up to the fifth round, uncommitted |
| seventeenth | `9b26c6c75d6ae0c791fc` | `baf9fcc186533abc2c5d` | bdce308 plus the changes up to the first part of the sixth round, uncommitted |
| eighteenth | `f287439e37161452be63` | `d0c062b592422f677b8b` | the committed code (bdce308 plus the changes made after it), uncommitted at that time |

**First session** (main menu and one Factory raid):

- A panel of 900 x 600 was ready 37 frames after it was created (about 0.35 s,
  the first browser view of the process), later panels after 18 (about 0.1 s).
  It was sharp and centred. The shop step logged its line at the first overlay.
- The test plugin's self test passed 23 of 23 checks on a panel: a channel post
  and its echo, `Retain` across a reload, `LatestOnly`, requests both ways
  (one answered from a thread pool thread), a request deadline, six script
  results, raw messages both ways, and two forged messages without the token,
  which were dropped.
- A click landed on the page pixel aimed at (one off vertically), button down
  and up arrived, typed text reached the focused field, a slider could be
  dragged.
- A click beside the panel on the game's menu bar did not reach the game. With
  only the HUD up, the same click opened the game's screen.
- Escape closed the panel, with its events in one frame; the test's `Toggle`
  hotkey opened it again. With that hotkey also a close key, one press closed
  an open panel and the `Toggle` of the same frame was ignored; one press
  opened a hidden one and it stayed open.
- A hidden panel's page reported `document.visibilityState` "hidden" and its
  `requestAnimationFrame` stopped.
- In the raid the panel was sharp over the game. W, A, S, D and Tab went to the
  page and the inventory did not open. Escape closed the panel, the game's
  screen stayed as it was, and a Tab after that opened the inventory.
- A detached overlay on a quad in the world was upright and part of the scene.
  `PointerDown` and `PointerUp` from the plugin reached the page's button, typed
  keys reached its field, and Escape gave the input back and left the picture.
- Of two panels, typing went to the top one, a click on the lower one made it
  the top, and one Escape closed only the top one.
- `LoadHtml` of 308,333 characters loaded in 86 ms and the page had all of it;
  1,500,000 were refused with the warning. A user script with a syntax error
  did not stop the second one. A `Navigate` to a remote `https` address that
  was not listed failed the overlay with `ViewFailed`.
- A quit from the raid with two panels up: the game was gone within 5 s, with
  no line of the library in the log at the quit.

Three things were wrong in that session:

1. After the page had gone to a foreign address, the library loaded the mod's
   markup again and the new document ran, but it never became ready: no
   `PageLoaded`, no retained values, sends buffered for good. Read from the
   code, the readiness rule asked the browser for its address, which after
   `LoadHtml` was still the foreign one.
2. One wheel notch arrived as `deltaY` 12.
3. When a close key closed the top panel, the page of the panel below got the
   same Escape as a keydown one frame later.

**Second and third session** (main menu and one Factory raid between them):

- The self test passed 23 of 23 on a panel, and in the third session also 23 of
  23 on a HUD and on a detached overlay.
- The first of the three: a markup page that sent itself to
  `https://127.0.0.1:6969/` came back with `PageLoaded` and its retained value
  after about 50 ms (7 frames at 120 fps), in both sessions. A second
  navigation to the same address brought no address report; the second session
  returned after 2.1 s, the third, with the early look at the address, after
  0.3 s. A third within ten seconds ended in the blank page with its warning,
  and a `LoadHtml` from the mod brought the page back.
- The second: one notch arrived as `deltaY` 104 and scrolled a list by 104
  pixels.
- The third: of two panels, Escape closed the top one. In the second session
  the panel below got the release of the key but not the press, in the third,
  with the extra frame, neither. A letter typed afterwards without a click
  reached it. A single panel closed by Escape got no key event of it.
- A page that posted an address report of the browser's own message protocol,
  naming an address it had not gone to, was not reloaded: one warning 0.5 s
  later said it was ignored, and the page stayed loaded.
- On a page whose policy allows inline scripts but not `eval`, a script with a
  result answered null with one warning, and ran exactly once; which of the two
  refusals the browser gave was not recorded.
- Fragments: `Navigate` to an address with `#a` loaded it; to `#b` it moved
  inside the document, with no `PageLoaded` and no warning within 13 s; the
  same address again reloaded after 0.3 s; `#c` read back as `location.href`
  with no reload.
- The game's shop opened with its content after four in-game overlays had been
  created. A panel opened over it, took typed text and closed with Escape; the
  shop stayed open and reacted to the mouse, and its exit led to the menu.
- The player character was killed by the test setup with a panel holding input.
  The panel stayed on the raid end screen and took clicks and text; a click on
  the game's button under the blocker did not reach it, and after Escape the
  same click did.
- A shape without area took the input away in the same frame and a click
  reached the game; taking the shape back gave the input back.
- `SetBounds(100, 100, 600, 400)` moved the panel and the page reported
  600 x 400, sharp. Whether the canvas component or the library resized it was
  not recorded.
- A quit with two panels, the HUD and a detached overlay alive: the game was
  gone within 5 s, with no line of the library at the quit.

**Fourth session** (main menu, the game at about 120 frames per second):

- The self test passed 23 of 23 on a panel.
- `alert` returned `undefined`, `confirm` `false` and `prompt` `null`, the three
  calls in 12 ms together, with no dialog on screen.
- `overlay.beginMove()` and `overlay.beginResize('bottom-right')` both resolved
  with `refused`, with one warning.
- A clicked file input gave the page the click and, in the same frame, the
  input's `cancel` event. No file dialog was on screen.
- A `download` link wrote its file despite the browser's switch (see
  [Downloads](#downloads)).
- A HUD got a `LatestOnly` post every frame. Visible, a plain `overlay.on`
  handler ran about 120 times a second, one with `{ latest: true }` about 60
  and a 100 ms timer 10. Hidden for 15 s, `document.visibilityState` read
  "hidden", the plain handler went on at 120 a second, the `latest` handler got
  no call and the timer ran once a second. Shown again, the `latest` handler
  ran again.
- `Opacity = 0.5` drew a screen panel half transparent. With `InjectTheme` the
  page read `--wo-gold` as `#c2ad6d`.
- `VirtualHosts` failed the overlay with `VirtualHostFailed`,
  `AcceptCertificates` with `AcceptCertificatesInvalid`.
- `SendKey` on a detached overlay with a focused field: `a` typed `a`; `B` typed
  a capital `B` while the key event's `key` read `b`; `Backspace` removed one
  character.
- With an in-game panel, HUD and detached overlay alive, a click-through window
  HUD and a framed window panel were created; both loaded and were on screen
  together with the in-game ones. After they were closed the game had its focus
  again and the in-game panel took a real click.
- The shop opened with its content with the in-game HUD alive, the HUD drawn
  over it, and its exit led to the menu.
- The stacking was as described under
  [The picture on the screen](#the-picture-on-the-screen).
- A quit from the menu with four in-game overlays alive: the process was gone
  within 5 s.
- The test plugin found no main camera in the menu for its quad; the detached
  overlay was ready and took `SendKey`.

**Fifth session** (main menu and one Factory raid, the game at about 200 frames
per second in the raid):

- The self test passed 23 of 23 on a panel.
- The download tries are listed under [Downloads](#downloads), the local
  `https` page under [Navigation](#navigation-there-is-no-veto).
- That build sent no permission orders. From a page at a local `https`
  address, geolocation, camera, microphone, notifications and clipboard-read
  read as `prompt` and clipboard-write as `granted`, a microphone request was
  refused with `NotAllowedError`, a geolocation request was unanswered after
  13 s with no prompt on screen; from markup (a `data:` address) all six read
  `denied`.
- The shop opened with its content with the download block active.
- A detached overlay of 1024 x 640, on a quad in front of the camera with the
  material from `CreateMaterial()`, showed its page upright and readable. The
  player's weapon was drawn in front of it and the game's blur lay over part of
  it. The test plugin cast the mouse onto the quad and called `PointerMove`,
  `PointerDown`, `PointerUp` and `Scroll`: a click at screen 860, 415 arrived at
  394, 174 in the page (the button sits at 396, 174) and its message reached the
  mod; three wheel steps were three wheel events that scrolled the list by
  360 px.
- A quit inside the raid with three in-game overlays alive: the process was gone
  within 5 s. The two exceptions logged in that time came from the game's own
  player teardown (`EFT.Player.OnDestroy`).
- The library's log of the session had its ready line and the Info line about
  the shop step, and no warning.

**Sixth session** (exclusive fullscreen; the library of 619f686, which sends no
permission orders and lacks the placement rule described above; observations
that the orders, the repeat or that rule address are marked):

- The start state was borderless (Unity `FullScreenWindow`) at 1920 x 1080.
- A switch to exclusive fullscreen through the game's settings screen with a HUD
  alive: the game reported `ExclusiveFullScreen` at 1920 x 1080. The HUD stayed
  visible and kept being fed (60 page frames a second, its corner markers in
  all four corners), seen in screenshots of the desktop.
- A panel in the main menu: the self test passed 23 of 23. A real click at
  screen 864, 414 arrived at 354, 175 in the page, typed text reached the
  field, two wheel notches arrived with `deltaY` 104 each and scrolled the list
  by 208 pixels, Escape closed the panel (`InputChanged` false,
  `VisibilityChanged` false, `Closed`). A frame read back from the game
  contained panel and HUD.
- Alt+Tab away and back: both overlays survived, the HUD kept being fed while
  the game was minimised, the panel still had input, the textures were the same
  objects. The page saw `keydown` for Control and Alt and no `keyup` for them.
- A change to 2560 x 1440 through the game's settings: the HUD followed with no
  `TextureChanged`. The 900 x 600 panel kept its place 510, 240 and was off
  centre (addressed by the placement rule). A real click at screen
  864, 415 arrived at 354, 176, and the wheel arrived too.
- At 1280 x 720, set by the test command, the HUD followed. The panel at
  510, 240 stuck out 130 pixels to the right and 120 at the bottom, so its
  scrollbar and lower part could not be reached (addressed by the placement
  rule).
- The window test consumer declined with its own message and no window HUD
  appeared.
- A Factory raid at 2560 x 1440: the HUD was visible, the detached overlay
  (1024 x 640, on a quad) visible and readable, softened in places by the
  post-processing, and a real click on the quad arrived at the right page
  coordinate. The panel with input got a click, Space arrived as `keydown` and
  `keyup` and pressed the focused button, Escape closed it. Frame time, one
  reading of 5 s each: with fed HUD, quad and hidden panel 102.7 frames per
  second (mean 9.7 ms, p95 9.9), without any overlay 106.6 (mean 9.38, p95
  9.75).
- A renderer crash forced with `Page.crash` on a panel with a page: the warning
  "loading the page again (attempt 1), because the page's process ended
  (Crashed)", `PageLoaded` 58 ms later, then 23 of 23.
- A loopback test server answered with an attachment. A clicked link: the
  server served it, no file was written, the page kept `window.overlay`.
  `Navigate` to the attachment: no file, after 10 s the load was reported as
  failed with the warning about no start, and the next load worked at once.
  Both times the Downloads folder's modification time changed although no file
  remained.
- A page at `http://127.0.0.1` (a secure context): geolocation read `prompt`, a
  notification request was pending after 4 s, a camera request ended with
  `NotFoundError` (no camera, so no verdict) (addressed by the permission
  orders).
- `Browser.setPermission` through a view's channel: after `denied` for
  geolocation the page read `denied`. Set for notifications through a second
  panel's channel, the first panel read `denied` too. After the second panel
  was disposed both read `prompt` again, including the one set through the view
  that lived on (addressed by the repeat).
- `EventDispatch.Manual`: for 11 s no event was delivered while the overlay's
  state already said the page was loaded; one `PumpEvents` call then delivered
  `VisibilityChanged`, `Ready`, `PageLoaded` and the queued channel messages, in
  that order, inside the call.
- `TextureChanged` was not raised once in the session (HUD size changes,
  renderer crash, raid).

**Seventh session**, first part:

- A panel without size and place at 1920 x 1080 borderless: a page of
  1536 x 918, drawn from 192, 81 to 1728, 999. After a change to 1280 x 720: a
  page of 1024 x 612, drawn centred from 128, 54 to 1152, 666, wholly on the
  picture with its scrollbar reachable (seen in a frame read back).
- A 900 x 600 panel with `SetBounds(2000, 100, 900, 600)` at 1280 x 720: drawn
  at 380, 100, its right edge on the picture's. Back at 1920 x 1080 it was at
  1020, 100, its right edge at 1920.
- A page at `http://127.0.0.1` (secure context true): `permissions.query` read
  `denied` for geolocation, notifications, camera, microphone, clipboard-read,
  midi, display-capture, accelerometer, gyroscope, magnetometer,
  idle-detection, local-fonts and window-management; clipboard-write read
  `granted` and persistent-storage `prompt` (neither is in the list).
  ambient-light-sensor could not be queried (`TypeError`), so nothing is known
  about it. Real requests: `Notification.requestPermission` answered `denied`
  after 11 ms, geolocation ended with error code 1 after 11 ms, clipboard
  `readText` was rejected with `NotAllowedError`, a microphone request with
  `NotAllowedError` after 56 ms, a camera request ended with `NotFoundError`
  (no camera, no verdict). On a page from `LoadHtml` (a `data:` address, not a
  secure context) every queried permission read `denied`, clipboard-write and
  persistent-storage too, so such a page says nothing about the orders.
- Comparison without the orders: after `Browser.resetPermissions` sent by hand
  the page read accelerometer `granted` and camera, clipboard-read,
  display-capture, geolocation, idle-detection, local-fonts, microphone, midi,
  notifications and window-management `prompt`. About 0.6 s later (the next
  repeat) all of them read `denied` (a sampler in the page read every 50 ms).
- A second panel disposed while the first one's page sampled its states every
  50 ms for 5 s: no state other than `denied` was seen.
- An overlay with one user script, first page from `LoadHtml`: the script found
  `window.overlay` (`object`). After `Navigate` to the test server's origin,
  not in `AllowedOrigins`: the script found it undefined, a script run later
  found it, and the warning about the late origin was logged. With the origin
  listed at `Create`: the script found `window.overlay`, no warning.
- Empty `CloseKeys`: the warning was logged when the overlay first took input,
  and Escape closed the overlay.
- `Navigate` to an address answering with a download: the warning about no
  start after 10.2 s, no file in the Downloads folder (its modification time
  changed again).
- A renderer crash on a panel with a page: "loading the page again
  (attempt 1), because the page's process ended (Crashed)", and the page loaded
  again.

**Seventh session**, second part:

- A renderer crash on an overlay never given a page: the warning "... no page
  is loaded again, because the mod has set none ...". A `Navigate` afterwards
  loaded its page (`PageLoaded` after 2.3 s).
- The self test passed 23 of 23 on a panel and 23 of 23 on a HUD, in
  borderless 1920 x 1080.
- `navigator.clipboard.writeText` from a real click in a panel's page at
  `http://127.0.0.1` succeeded. From a script without a click, while the page
  did not have focus, it was rejected with `NotAllowedError` (the browser's own
  rule about focus, not the engine's order).
- Before the first click in a panel `document.hasFocus()` was false, after a
  click true. When the game window then lost focus (Alt+Tab, task switcher
  open) the page got no `blur`, `hasFocus()` stayed true and `visibilityState`
  "visible". So a page is not told that the game lost focus, and together with
  the Alt+Tab of the sixth session a key that is down at that moment gets no
  `keyup`.
- Exclusive fullscreen, set by the test command: at 1920 x 1080 the game
  reported `ExclusiveFullScreen` and the panel's self test passed 23 of 23. At
  1280 x 720 the 900 x 600 panel was drawn centred at 190, 60, wholly on the
  picture, and the HUD's corner markers were in all four corners (frame read
  back).
- A Factory raid in exclusive fullscreen at 1920 x 1080: HUD and detached quad
  visible; on the panel with input a real click at screen 864, 414 arrived at
  354, 175, and Escape closed it. HUD and panel were the ones created in the
  main menu: the log has one creation of each, before the raid, and none
  after. Frame time, one reading of 10 s each: with
  fed HUD, quad and hidden panel 177.4 frames per second (mean 5.6 ms, p95 5.8,
  slowest 8.8), without any overlay 181.2 (mean 5.52, p95 6.27, slowest 19.8).
- The library's warnings in both parts were the ones named above and no others.
  No error was logged.

**Eighth session** (main menu, the committed build):

- The self test passed 23 of 23 on a panel in borderless 1920 x 1080 and 23 of
  23 on a HUD in exclusive fullscreen.
- The game's shop with a HUD and a hidden panel alive, so with the download and
  permission orders in force and repeated: opened from the main menu in
  borderless, it showed its content, and a click on another category showed
  that category. The HUD was drawn over the shop and kept being fed (60 page
  frames a second).
- With the shop open, the test command switched to exclusive fullscreen (the
  game reported `ExclusiveFullScreen` at 1920 x 1080). The shop's page stayed,
  a click on a third category showed it, and the shop's exit button led back to
  the main menu.
- Not done: opening the shop while already in exclusive fullscreen, a purchase
  and a download in the shop.
- The library logged no warning and no error in the session.

**Ninth session** (main menu, borderless 1920 x 1080, two game starts):

- `Create` from a plugin's `Load`, first start: the test plugin created its HUD
  inside `Load`, 1.7 s before BepInEx loaded the plugin of SPT's shop
  assembly. The library ran the shop setup 5.7 s after the call, when the
  frames began, and logged its Info line. The HUD was `Ready` at frame 13 and
  its page loaded at frame 15, with an inner size of 1920 x 1080 and 60 page
  frames a second. The game's shop then opened from the main menu and showed
  its content with the HUD drawn over it, the shop's exit button led back, and
  the self test passed 23 of 23 on that HUD.
- The template `examples/spt50/InGamePlugin.cs`, second start: the file as it
  is, built as a plugin of its own with the two packages of the README's
  quickstart, without the test plugin. A real press of F7 in the main menu
  opened the panel, 720 x 460 in the centre of the picture, and the library
  logged the shop setup's Info line at that moment. A real click on the page's
  button brought the mod's answer into the page. F7 closed the panel and the
  next F7 showed it with the page as it was. A second click brought a new
  answer, Escape closed the panel and F7 showed it again.
- Both starts ended with a quit while the overlay was alive, the HUD in the
  first and the shown panel in the second: the test bridge had no answer for
  5 s, and the host's status then showed no game process.
- Not run from the template: its window fallback, its `Failed` handler, and
  the outlines for a HUD and a detached overlay (`InGameShapes`), which
  nothing in the template calls.
- The library logged no warning in either start, and neither log holds an
  error line.

**Tenth session** (2026-12-25, SPT 5.0.0, main menu and hideout, picture
1920 x 1080 as the self test logged it, two game starts; no raid):

- 22 plugins were loaded: SPT's four, the library with its demo and its two test
  plugins (one DLL), and fourteen others, of which only the test bridge was
  used. The library hash is the one the test plugin logged at start.
- Self test, first start: 38 of 38 checks on a panel, 33 of 33 on a HUD and
  33 of 33 on a detached overlay. Among them were the 15 checks new in this
  build: request-right-after-reload, sent-request-answered-on-reload,
  request-after-replaced-document, the four prototype-name checks,
  retarget-keeps-what-follows, retarget-answers-unsent-request,
  test-page-restored, and on the panel also panel-blocker-on-show,
  panel-blocker-after-hide, panel-covers-point, panel-covers-after-hide and
  panel-restored.
- On the panel, a request made right after a reload was answered after 15 ms
  (deadline 15 s). A request the replaced document had received got null 16 ms
  after the reload (deadline 20 s). Requests on `toString`, `constructor` and
  `__proto__` without a responder answered null after 16 ms. The request
  buffered for a skipped page got null after 0 ms.
- The blocker was there inside the `InputChanged(true)` handler in the frame of
  `Show` and gone after `Hide`. `PanelCovers` at a panel of 600 x 400 at
  100,100 was true at the centre and 3 px inside each edge, false 3 px outside
  each edge, and false at the centre after `Hide`.
- `manualflood`: 1 of 1. After 1,024 posts in one frame, a callback that asks
  again on null ran 0 times before `PumpEvents` and once after one
  `PumpEvents`. The library logged its one warning about 1,024 waiting
  commands.
- `earlydispose`: 2 of 2. The callback of `Show` answered `Disposed` once after
  2 frames, and by reflection no browser had been created. Other overlays had
  been created in that process before, so the shop setup was already done: that
  none starts for such a handle in a fresh process was not observed.
- The panel's renderer was ended three times with the DevTools message
  `Page.crash`, about 5 s and 2.7 s apart. The first time the library logged
  `loading the page again (attempt 1), because the page's process ended (Crashed).`
  and `PageLoaded` came 50 ms later; the second time the same with attempt 2
  and `PageLoaded` 50 ms later; the third time
  `the overlay is dead, because the page's process ended (Crashed) and this keeps happening; dispose it and create a new one.`
  with `Failed` (`RendererCrashed`), `Closed`, `InputChanged(false)` and
  `VisibilityChanged(false)` in the same frame. There was one warning per end,
  and no second report was counted. The HUD and the detached overlay kept
  reporting frames throughout.
- Demo, main menu: F6 showed the in-game panel and the mod's value arrived
  ("120 fps"); a click on "Ask the game" brought `the game says 120 fps` into
  the page; a click on "Send to game" logged
  `The in-game panel said on 'button': pressed`; F6 closed it. F5 showed the
  HUD, a caption at the top and a frames-per-second card at the bottom left,
  and the game's menu stayed usable under it. F3 logged the no-main-camera line
  and created nothing.
- The game's shop, opened from the hideout with the demo HUD shown, showed its
  category list and offers with the HUD drawn over it. F6 then showed the demo
  panel over the shop, and F6 closed it.
- F3 in the hideout's overview, first demo build: no screen was to be seen. That
  build placed the quad level with the camera, the overview camera looks down
  steeply, and the quad stood outside the picture. The demo was changed to place
  it along the view and to log a line, and the second start ran that.
- Library log lines of the first start, in full: the ready line, the shop setup
  Info line, the flood warning and the three renderer warnings. No other
  warning or error from the library.
- Second start, F3 in the hideout's overview: the screen stood in the middle of
  the picture, turned to the camera, showing the page with a moving bar and a
  frames-per-second value that changed (227, then other values); the hideout's
  own icons were drawn over it. The Info line was logged.
- After the hideout was entered in first person, the screen placed from the
  overview was not in the picture, as it stays where it was put. F3 removed it
  (logged) and F3 again placed a new one upright in front of the camera (203
  and 205 fps on two screenshots 18 s apart). F10 then showed the window demo
  panel in front of it, a window overlay and an in-game overlay of the same
  plugin at the same time; F10 closed it and F3 removed the screen.
- Library log lines of the second start: the ready line, the shop setup Info
  line and, when the window demo panel was opened,
  `using WebView2 runtime 159.0.4402.78.` No warning or error from the library
  or the demo.
- Both starts were ended with a quit request through the test bridge, after
  which the game process was gone.

**Eleventh session** (2026-12-25 from 12:07 to 12:09, SPT 5.0.0, the game's
runtime logged as .NET 10.0.16, Direct3D 11, picture 1920 x 1080, borderless
fullscreen as the test plugin logged it, one game start, main menu only; no
raid, no hideout):

- A short control run of the code of the third round of changes, on the same
  machine as before. The committed code differs from it only in the address
  formatter, changed afterwards. The screen
  mode was not changed. The same 22 plugins loaded as in the tenth session, fourteen
  of them others, of which only the test bridge was used. The library, 335,360
  bytes, is the one whose hash the test plugin logged at start.
- `selftest panel`: 38 of 38 checks passed. `selftest hud`: 33 of 33.
  `selftest detached`: 33 of 33.
- The demo's in-game panel (F6) appeared in the main menu and showed the value
  the mod posts ("120 fps"); a click on "Ask the game" brought
  `the game says 120 fps` into the page; F6 closed it.
- The demo's window panel (F10) appeared ("Hello from HTML", "fps:120"); a click
  on "Send to game" logged `The page said: button one`; F10 closed it. This is
  the window engine in the game, its own files as committed: one message from the
  page to the mod and the mod's posts to the page.
- Library log lines of the whole start: the ready line, the shop setup Info
  line, and `using WebView2 runtime 159.0.4402.78.` when the window panel was
  opened. No warning and no error from the library, its test plugins or its
  demo.
- The game ended on a quit request through the test bridge; the log ends with
  the test plugin's `OnDestroy` lines and the process was gone. No screenshot
  was kept.
- Not run in this session: everything else. In particular nothing of the third
  round's own changes is exercised by it (no drag, no question on a reserved
  channel, no log line with a file path), and the later changes to the address
  formatter came after it; it shows that the code of the third round loads and that the self
  tests and the two demo panels behave as in the tenth session.

**Twelfth session** (2026-12-25 from 13:08 to 13:12, SPT 5.0.0, one game
start, main menu only; no raid). The test plugin logged the runtime line
`runtime: .NET 10.0.16; unity 6000.5.7f1; graphics Direct3D11; fullscreen mode FullScreenWindow; main thread 2; apartment STA`:

- The committed code. The same 22 plugins loaded as in the eleventh session.
  The library was 337,408 bytes, the test plugin 220,672 bytes.
- The test plugin's `Format check`, once:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=10.0.16`.
- The self test, once per overlay kind:
  `CHECK selftest SUMMARY passed=38 failed=0 overlay=panel`,
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=hud` and
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=detached`.
- The demo's in-game panel was opened with its key, both buttons were clicked
  with the mouse (`The in-game panel said on 'button': pressed`; the page showed
  `the game says 120 fps`), and the key closed it. The window panel was opened,
  its button clicked (`The page said: button one`), and closed.
- No line of level Warning, Error or Fatal that names the library, and no line
  of level Error or Fatal from any source.
- An ordinary quit was asked through the test bridge; the game process was gone
  within the five seconds the wait asked for.
- Not done: a raid, the HUD and the screen in the world of the demo, exclusive
  fullscreen, a provoked renderer end.

**Thirteenth session** (2026-12-25 from 13:36 to 13:40, SPT 5.0.0, one game
start, main menu and one Factory raid with the AI amount set to none). The test
plugin logged the same runtime line as in the twelfth session:

- The library, the test plugin and the demo built from dd06935. The same 22
  plugins loaded as in the twelfth session. The library was 337,408 bytes, the
  test plugin 220,672 bytes.
- In the raid, the self test, once per overlay kind:
  `CHECK selftest SUMMARY passed=38 failed=0 overlay=panel`,
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=hud` and
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=detached`.
- The demo's in-game panel in the raid: its key opened it
  (`The in-game panel took keyboard and mouse.`), a click on `Ask the game`
  brought `the game says 188 fps` into the page, a click on `Send to game`
  logged `The in-game panel said on 'button': pressed`, and the key closed it
  (`The in-game panel gave back keyboard and mouse.`).
- The demo's HUD in the raid: its key showed the label at the top and the
  frames-per-second field at the lower left, which read 186, 184, 194, 190, 188
  and 186 on six screenshots.
- The demo's screen in the raid: its key logged
  `The in-game screen stands 1.2 m in front of the camera; the same key removes it.`
  while the camera faced a piece of furniture at close range, and the
  screenshot taken after it showed no screen; whether the furniture hid it was
  not checked. The view was turned around, the key removed the screen
  (`The in-game screen is removed.`) and placed a new one, which a screenshot
  showed upright in front of the camera with its bar and `194 fps`. After a
  turn of 35 degrees it stood at the left of the picture, seen at an angle, in
  the place where it had been put.
- With the HUD and the screen shown, the panel's key opened the panel over the
  raid picture, with the answer of the earlier click still on its page. Escape
  closed it (the same line about keyboard and mouse), and the screenshot taken
  after it showed the raid picture without the game's own menu. The key of the
  screen then removed it.
- Another installed mod drew its minimap in the upper right corner of the
  picture during the raid; it is on all eight screenshots, beside the library's
  overlays. It was not operated, and no step set out to test the two together.
- The raid was left with the game's own disconnect and its end screens. In the
  main menu the panel was opened and closed once more with its key.
- No line of level Warning, Error or Fatal that names the library. The log has
  621 lines of level Warning from other sources, among them two from the
  game's browser about a transparent view whose page sets a background, logged
  during the HUD self test as in the twelfth session, and one line of level
  Error, from the game, about a quest that was not found, logged while the
  raid was left.
- An ordinary quit was asked through the test bridge in the main menu with no
  overlay alive (`disposing 0 overlays at OnDestroy`); the game process was
  gone within the five seconds the wait asked for.
- Not done: the hideout, exclusive fullscreen, the window panel of the demo,
  the format check, a provoked renderer end, a click on the screen in the
  world. The HUD's key was pressed a second time at the end and no screenshot
  was taken after it, so its hiding in the raid was not seen.

**Fourteenth session** (2026-12-25 from 16:39 to 16:42, SPT 5.0.0, one game
start, main menu only; no raid). The test plugin logged the same runtime line
as in the twelfth session, and so it did in the four sessions that follow:

- The library after the second round of the changes that followed the
  regression review of `bdce308`; the library file is older than the later
  changes to the window engine. 21 plugins loaded, the demo not among them, and
  the same 21 in the four sessions that follow.
- One run of each step of the in-game test plugin: `retarget-cold` 8 rows,
  `retarget-order` 3, `quick-targets` 20, `redirect-answer` 10 and
  `variant badorigin` 3, none with a FAIL, and
  `CHECK selftest SUMMARY passed=38 failed=0 overlay=panel`,
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=hud` and
  `CHECK selftest SUMMARY passed=33 failed=0 overlay=detached`. The log has 148
  CHECK lines with PASS and none with FAIL.
- The window test plugin's HUD and panel were created beside the in-game
  overlays and logged `PageLoaded` each.
- Three lines of level Warning that name the library, each one a step sets out
  to get: two of `redirect-answer` (a buffered send and a message dropped for a
  page that is not the mod's target) and one of `variant badorigin` (the origin
  that is ignored). The marker texts of the rejected origin occur nowhere in the
  log. No line of level Error or Fatal from any source.
- An ordinary quit was asked through the test bridge in the main menu with the
  two window overlays and the in-game overlays alive; the log ends 0.3 s after
  the first quit signal.

**Fifteenth session** (2026-12-25 from 19:25 to 19:28, SPT 5.0.0, one game
start, main menu only; no raid):

- The library after the fourth round of those changes, with the test plugin
  file of the fourteenth session. The session was for the two browser events
  that round subscribes (`ContentLoading`, `SourceChanged`) inside the game
  process; the navigation cases of the window engine are run by the probe, not
  here.
- The window test plugin's HUD and panel logged `PageLoaded` 0.3 s after the
  first was switched on, and `Report` gave `visible=True pageLoaded=True` for
  both. Both were hidden and shown again once, and `Report` gave the same, with
  no second `PageLoaded`.
- `CHECK selftest SUMMARY passed=38 failed=0 overlay=panel` and
  `CHECK quick-targets SUMMARY pass=20 fail=0`; 58 CHECK lines with PASS and
  none with FAIL.
- No line of level Warning, Error or Fatal that names the library, and no line
  of level Error or Fatal from any source.
- An ordinary quit with the two window overlays and three in-game overlays
  alive: the log ends 0.3 s after the first quit signal, and the game process
  was gone within the five seconds the wait asked for.

**Sixteenth session** (2026-12-25 from 21:03 to 21:07, SPT 5.0.0, one game
start, main menu and one Factory raid with the AI amount set to none):

- The library after the fifth round of those changes, with the same test
  plugin file.
- In the raid, one run of each step: the self test with
  `passed=38 failed=0 overlay=panel`, `passed=33 failed=0 overlay=hud` and
  `passed=33 failed=0 overlay=detached`, `quick-targets` 20 rows,
  `retarget-cold` 8, `retarget-order` 3, `redirect-answer` 10 and
  `variant badorigin` 3, none with a FAIL. The window test plugin's panel was
  shown in the raid, and `Report` gave `visible=True pageLoaded=True` for it and
  for the HUD.
- A still of the game's own frame from the raid shows the in-game panel and the
  HUD strip sharp over the scene; the page counted 60 and 61 frames a second.
- The raid was left with the game's own disconnect. In the main menu the self
  test of the HUD ran once more (`passed=33 failed=0`).
- 181 CHECK lines with PASS and none with FAIL. Three lines of level Warning
  that name the library, the same three as in the fourteenth session. One line
  of level Error, from the game, about a quest that was not found, logged while
  the raid was left.
- An ordinary quit in the main menu with the window HUD, the hidden window
  panel and the in-game overlays alive; the log ends 0.3 s after the first quit
  signal, and the game process was gone within the five seconds the wait asked
  for.

**Seventeenth session** (2026-12-25 from 22:53 to 22:54, SPT 5.0.0, one game
start, main menu only; no raid):

- The library after the first part of the sixth round of those changes (a
  navigation the page starts that ends without a document), with the same test
  plugin file. A short check that the changed window engine loads and runs in
  the game.
- The window test plugin's HUD and panel logged `PageLoaded` 0.3 s after the
  first was switched on; `Report` gave `visible=True pageLoaded=True` for both.
- `CHECK selftest SUMMARY passed=38 failed=0 overlay=panel` and
  `CHECK quick-targets SUMMARY pass=20 fail=0`; 58 CHECK lines with PASS and
  none with FAIL.
- No line of level Warning, Error or Fatal that names the library, and no line
  of level Error or Fatal from any source.
- An ordinary quit with the two window overlays and three in-game overlays
  alive: the first quit signal at 22:54:51.394,
  `disposing 2 overlays at OnDestroy` at 22:54:51.733, the log ends at
  22:54:51.736, and the game process was gone within the five seconds the wait
  asked for.

**Eighteenth session** (2026-12-25 from 23:37 to 23:41, SPT 5.0.0, one game
start, main menu and one Factory raid with the AI amount set to none):

- The library and the test plugin built from the code as it was committed
  afterwards. The library was 347,648 bytes, the test plugin 261,632 bytes.
- In the main menu the window test plugin's HUD and panel logged `PageLoaded`
  0.3 s after the first was switched on, and `Report` gave
  `visible=True pageLoaded=True` for both. The window panel was switched off
  before the raid was entered and on again in the raid.
- In the raid, one run of each step, with the counts of the sixteenth session:
  the self test with `passed=38 failed=0 overlay=panel`,
  `passed=33 failed=0 overlay=hud` and `passed=33 failed=0 overlay=detached`,
  `quick-targets` 20 rows, `retarget-cold` 8, `retarget-order` 3,
  `redirect-answer` 10 and `variant badorigin` 3, none with a FAIL. `Report` in
  the raid gave `visible=True pageLoaded=True` for the window panel and the
  window HUD.
- A still of the game's own frame from the raid shows the in-game panel and the
  HUD strip sharp over the scene; the page counted 59 and 60 frames a second.
  It shows no interface of another mod, and, being the game's frame, no window
  overlay.
- The raid was left with the game's own disconnect, with the window panel and
  the in-game panel switched off before. In the main menu the self test of the
  HUD ran once more (`passed=33 failed=0`).
- 181 CHECK lines with PASS and none with FAIL. Three lines of level Warning
  that name the library, the same three as in the fourteenth session. One line
  of level Error, from the game, about a quest that was not found, logged while
  the raid was left.
- An ordinary quit in the main menu with the window HUD, the hidden window
  panel and two in-game overlays alive: the first quit signal at 23:41:20.891,
  `disposing 2 overlays at OnDestroy` at 23:41:21.248, the log ends at
  23:41:21.250, and the game process was gone within the five seconds the wait
  asked for.
- Not done in the fourteenth to the eighteenth session: the demo, the hideout,
  exclusive fullscreen, the format check, a provoked renderer end, a click or a
  key into an overlay.

**The two sessions of the SPT 4.1 build in the SPT 4.1 game.** These are not
sessions of the in-game engine. The first was the first run of the 1.16.0 build
for SPT 4.1 in the SPT 4.1 game (2026-12-25 from 13:15 to 13:18, SPT 4.1.7, one game start, main menu only; no raid, about three
minutes). The game installation held 54 plugin files, several of them mods that
use the library.

- Files: library `Anvil-WebOverlay.dll` 188,416 bytes, SHA-256
  `0245afe1a1c936219e8c8454a012a442ca7624982b43401f52fbfa434ee90fbe`; test
  plugin 64,512 bytes, SHA-256
  `add030cbaf542e31f59db59cf8a9cadefb08d76379efb54511cfb80d1cb5338b`; the
  demo's SHA-256 starts `825977521accf45244ec`.
- The library logged `Anvil-WebOverlay 1.16.0 ready.`
- `Format check`, once, on the game's Mono:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=Mono 4.0.30319.42000`.
- The test plugin's `Panel` and `Hud` were switched on, both logged
  `VisibilityChanged: visible`, a screenshot showed both, and `Report` gave
  `report: library 1.16.0.0 (product 1.16.0); 'GameTest panel' visible=True pageLoaded=True transparency=None; 'GameTest hud' visible=True pageLoaded=True transparency=Composition; 'GameTest cursor' not created; OverlayHost.Stopping reads False`.
  Both were switched off again and logged `VisibilityChanged: hidden`.
- The demo (its keys were set for the session, the stored configuration of that
  installation has them cleared): the window panel was opened, its button
  clicked (`The page said: button one`), and closed with its key while the panel
  had the keyboard. The HUD was shown and hidden with its key. The glass panel
  was shown, `Ask the game` answered on the page with `the game says 60 fps`, and
  `Send to game` logged `The glass panel said on 'button': one`.
- Another installed mod that uses the library opened its own window panel with
  this build, and the panel drew its content (seen in a screenshot). That was not
  planned: one of the demo's keys is also that mod's key.
- No line of level Warning, Error or Fatal that names the library.
- An ordinary quit was asked through the test bridge while the glass panel and
  that other mod's panel were shown. The test plugin logged
  `quit order: Application.wantsToQuit` at 13:18:27.585 and
  `disposing 2 overlays at OnDestroy` at 13:18:28.185; the log ends at
  13:18:29.084, and the process was gone.
- Not done in the SPT 4.1 game: a raid, the cube of the demo, the forced
  click-through key, the cursor HUD, `Dispose at`, `Dispose and quit`,
  `Stall overlay thread ms`, exclusive fullscreen, any of the fault cases.

The second session (2026-12-25 from 23:58 to 23:59, SPT 4.1.7, one game start,
main menu only; no raid, about one minute) ran the library built from the code
as it was committed afterwards, the file the last full pass of the probe ran
against. 44 plugins loaded.

- Files: library `Anvil-WebOverlay.dll` 197,120 bytes, SHA-256
  `1f89f4df842b6e4f28216849bebf62a988cfb7c82180550690643b4681318074`; test
  plugin 64,512 bytes, the file of the first session. The demo was not
  installed.
- The library logged `Anvil-WebOverlay 1.16.0 ready.` and
  `using WebView2 runtime 159.0.4402.78.`
- The test plugin's `Hud` and `Panel` were switched on; both logged
  `VisibilityChanged: visible` and, 0.4 s after the first was switched on,
  `PageLoaded`. `Report` gave `visible=True pageLoaded=True` for both. Both
  were switched off (`VisibilityChanged: hidden`) and on again, and `Report`
  gave the same, with no second `PageLoaded`.
- `Format check`, once:
  `format check: SUMMARY rows=5 addresses=119 differ=0 marker=0 threw=0 odd=31 bad=0 runtime=Mono 4.0.30319.42000`.
- No line of level Warning, Error or Fatal that names the library, and no line
  of level Error or Fatal from any source.
- An ordinary quit was asked through the test bridge with both overlays shown.
  The test plugin logged `quit order: Application.wantsToQuit` at 23:59:39.581
  and `disposing 2 overlays at OnDestroy` at 23:59:40.089; the log ends at
  23:59:40.585, and the process was gone.
- Not done in this session: a raid, the demo, and everything the first session
  lists as not done.

**The error paths of the shop setup, in a console harness** against the library
DLL, each case its own process, with a stand-in for SPT's type (the build of the
fourth session; this code was the same in the fifth). No shop assembly, or the
mark already true: go on, nothing invoked. The right shape: invoked once, Info
line. A throw before or after setting the mark: every call refused, the mark
back to false, invoked once. A return without the mark: refused, invoked again
on each create. A method with a parameter, a public mark, a missing mark or
type, a throwing static constructor: refused. A mark that cannot be written
with a throwing setup: refused on every call with the restart text. Nothing was
thrown to the caller.

Frame times in the Factory raid, windows of 5 s:

| Session | Overlay | Frame time | Frames per second |
|---|---|---|---|
| first | none | 5.2 ms | 190.9 |
| first | full-screen HUD, one `LatestOnly` post every frame | 5.4 ms | 185.2 |
| later | none visible | 5.5 ms | 182 |
| later | full-screen HUD, not fed | 5.5 ms (p95 5.58) | 181.9 |
| later | full-screen HUD, one message every frame | 5.78 ms (p95 5.91) | 172.9 |
| fifth | full-screen HUD fed every frame, detached quad, hidden panel (one reading, no baseline) | 4.9 ms (p95 5.1, slowest 5.6) | 203 |

**Not measured:**

- Recordings and streams of the game picture (whether capture software picks up
  in-game overlays).
- More than one monitor, display scaling other than 100 %, HDR.
- A picture larger than 2560 x 1440. Page sizes are clamped to 4096 pixels a
  side, so a HUD on a wider picture is asked for at 4096.
- A game process without graphics (a headless client). `IsAvailable` asks only
  whether the browser's assembly loads.
- Another mod that starts the game's browser before the library ran the shop
  setup; the warning for it was not seen in the game.
- `InGameOverlays.Create` during a raid load. The call only queues; the view
  is built on a later frame. From a plugin's `Load` it was run once, in the
  ninth session.
- A panel larger than the picture, and `SetBounds` with negative values: the
  rule is read from the code only. What was run is a panel pushed past the
  right edge and the default panel after the picture shrank.
- A default-size panel when the picture grows, and a detached overlay across a
  resolution change beyond what the sixth session saw.
- A camera request on a machine with a camera; ambient-light-sensor.
- A purchase, a download or any page of the game's shop beyond its category
  lists and offers while the download and permission orders are in force (the
  category lists worked, the eighth session; the category list and offers showed,
  the tenth), and opening the shop while already in exclusive fullscreen (it was
  opened in borderless and the mode switched then).
- Other mods that draw their own interface, and multiplayer setups of any
  kind.
- A lock on the game's controls that cannot be taken, and AltGr with close
  keys.
- A real click or wheel over a panel that covers a detached overlay (the test
  plugin's pointer feed is gated on `PanelCovers`, but no real pointer input
  was sent to it), and `PanelCovers` with a picture size that differs from the
  window's.
- A reload after a renderer end that does not start, and a failed subscription
  to the event for a failed browser process.
- A failed browser process, a reload that starts and does not finish, and an
  ended process on a HUD or a detached overlay.
- The browser refusing the page scripts, a user script or the page script for a
  new origin, and refused download or permission orders.
- The drag refusal reaching a document that is not the target, and a
  fragment-only `Navigate` onto a document of another origin.
- A `Dispose` during the reveal frames of a panel, and the shortened addresses
  in the warnings of this engine.
- The template's material restore and its `ChannelsFailed` fallback (compiled
  only).
- The demo's in-game overlays in exclusive fullscreen, its `ChannelsFailed` and
  `Failed` handlers, and its screen across a scene change.
- Whether the browser drops the download setting when another view's channel
  closes, and the exact moment at which it drops permission overrides (that it
  does was measured, and the repeat covered it in one run).
- Exclusive fullscreen beyond one machine with Direct3D 11 in three sessions.
- The error paths of the shop setup in the game.
- Whether a browser process stays behind after the game has quit.

## The proof behind it

[`tools/Probe`](../tools/Probe) is a host that drives the built DLL outside
the game. It is the proof behind every hand-bound vtable slot in this library
and the source of every row in [FAULT-TESTS.md](FAULT-TESTS.md); it ships in
no release. A slot number read off a header is a guess until something observable
changes because of it. `tools/Audit-SoftDependency.ps1` is the same idea
pointed at consumers: the soft-dependency rules are mechanical, so the build
enforces them.

The last pass for 1.16.0 ran in the night from 2026-12-25 to 2026-12-26 on the
development machine, outside the game, with WebView2 runtime 159.0.4402.78
against the 4.1 library built from the final code (SHA-256 starting
`1f89f4df842b6e4f2821`, the file the second session in the SPT 4.1 game ran),
one mode at a time, each mode once: 52 modes, each with exit code 0, 1275 PASS
lines, no FAIL and no SKIP. Of these, the 44 modes of the passes before the
regression review of `bdce308` had 453 PASS lines, the five modes added after
that review 801 (`redirect-answer` 21, `log-options` 16, `retarget-cold` 136,
`retarget-order` 22, `quick-targets` 606) and three more existing modes
(`vhost-fail`, `vhost`, `visibility`) 21. `quick-targets` then ran once more
alone against the same file, again with 606 PASS lines and no FAIL. The runs
made between the regression review and this pass, with the code as it was at
each time, are counted in [FAULT-TESTS.md](FAULT-TESTS.md).

The pass before the regression review ran on 2026-12-25 with the same runtime
against the 4.1 library built from the code as it was then, one mode at a time,
each mode once: 44 modes, each with exit
code 0, 453 PASS lines, no FAIL and no SKIP. It was the fifth full pass of that
day; the first (43 modes, 446 PASS lines) and the second to fourth (44 modes,
453 PASS lines each) ran before later changes to the library, also with no FAIL
and no SKIP. Two more passes were stopped by hand, after 13 and after 12 modes,
because the address formatter changed again; no row of them had failed, and they
are not counted.
Eight of the modes were new then
(`tools/Probe/Round23.cs`, 50 rows) and 36 are existing ones run as a
regression pass (403 PASS lines); modes that send real input were not run. As a
counterproof the first seven new modes were run once against the library
packaged from 69818d7: 36 of their 43 rows fail there, and the 7 that pass are
setup, precondition or guard rows. The counterproof was run before the last
changes of the pass and not repeated. The eighth new mode, `log-format`, was not
run against that library, which has no formatter. Its counterproofs are two
script calls outside the probe, once each. One called the formatter of the tenth
session's 5.0 build with the two drive paths of row 468 that carry a `#`: they
gave `file:MARK` and `file:a`. The other called the eleventh session's 5.0 build
with encoded separators, the four-slash form and a query after a drive path,
and it printed more than the last part of the path. Later script calls gave the
final code 105 inputs and earlier builds of the working tree single inputs; they
are under [how it works](#how-it-works-and-why-it-looks-like-this), at the
address formatter. See [FAULT-TESTS.md](FAULT-TESTS.md) for what the probe
measures.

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
