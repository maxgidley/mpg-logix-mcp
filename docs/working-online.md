# Working online

How mpg-logix-mcp works with a running controller, and what the Logix Designer SDK cannot do.

## Echo only, by default

Out of the box the server works online with FactoryTalk Logix Echo only. Going online, uploading and downloading are
refused unless:

- the communications path uses the `EmulateEthernet` driver, to an address of this PC (e.g.
  `EmulateEthernet\127.0.0.1`), and
- the device answering there identifies itself as an Echo controller (its product name starts with "Emulate").

To work with real controllers, set `MPG_LOGIX_ECHO_ONLY=0` (or `false`, `off`, `no`) in the server registration and
restart Claude. `logix_status` then shows "Echo-only check is OFF: real controllers allowed." The other settings
still apply: tag writes, online edits and mode changes need `MPG_LOGIX_ENABLE_LIVE_WRITES`, downloads need
`MPG_LOGIX_ENABLE_DOWNLOAD`, and the approval form (or confirmation token) stays. `logix_test_on_echo` never runs on anything but Echo.

## Getting online

The project open in the server must be the one the controller holds. If you don't have that file, upload it:
`logix_upload` writes what the controller holds, with its current tag values, to a new .ACD and opens it. Then
`logix_go_online`.

A controller only goes online with the **exact** project file that was last downloaded to it (or uploaded from it).
A copy of that file, saved before the download, is refused with `RxCL_E_CHANGE_LOG_HAS_WRAPPED` or
`RxCL_E_IMAGES_INCOMPATIBLE`. So **save the project right after a download**, and upload when in doubt.

While online, offline edits are refused: in Logix Designer they would become online edits. Go offline first.

If the connection drops (the controller restarts, Echo is closed, a cable is pulled), the next online tool says so
and marks the project offline. A restarted Echo controller is empty, so download to it again.

## Reading and writing tags

The SDK reads and writes **whole tags only**. The server reads a whole tag and picks out members, array elements
and bits itself, using the data type layouts in the project. That is why the project must match the controller.

- Logix stores an AOI's members in the order they were created, which can differ from the order its definition
  lists them. When the project's own data can't confirm the order, that AOI's members are not decoded and the read
  says why.
- Writing a member, element or bit (`rewriteWholeTag=true`) reads the whole tag, changes it, and writes all of it
  back, usually within a second. Anything the controller changed in that tag in between is undone. For an AOI
  instance that includes its timers, one-shots and latches. Several members of one tag share one rewrite.
- Whole BOOL, integer, REAL and STRING tags are written directly.

## Online rung edits

`logix_edit_rungs` on an online project is an online edit, in one of three modes:

| Mode | What happens |
|---|---|
| `pending` (default) | The rungs are in the project on your PC only. The controller doesn't have them and keeps running. Save the project and open it in Studio to review them, or send them later with `finalize`. Closing without saving drops them. |
| `finalize` | The rungs go to the controller and run at once. |
| `accept` | The rungs go to the controller as accepted edits that don't run until they are tested in Studio. Every edit already pending in that program goes with them. |

After an `accept`, Logix refuses **every** further online import into that program until the accepted edits are
tested and assembled, or cancelled, in Studio (Logic > Online Edits). The SDK has no call for testing, assembling or
cancelling, so this server can't do it, and it refuses an edit to such a program up front. `logix_online_edits`
lists what is pending and what is accepted. Prefer `finalize` when you want the change to run.

The modes above were tested in Run. In Program mode, rungs imported in any mode showed as normal rungs straight away.

Tags the rungs need are created on the controller at once, even for a pending edit.

## Downloading and changing mode

`logix_download` replaces everything on the controller with the open project, including current tag values. A
controller in Run is switched to Program first (Logix doesn't download to a running controller); with
`thenRun=true` it is put back in Run afterwards. A download takes about half a minute on Echo.

`logix_set_mode` switches between Run, Program and Test.

Both ask you to approve in a form first (your name and Approve), as do tag writes, tests and online edits that are
accepted or finalized. With `MPG_LOGIX_SKIP_APPROVAL_PROMPT=1`, or in a client that can't show forms, downloads and
mode changes take a confirmation instead: the first call describes what will happen and returns a token, the second
call with the token does it.

## Tests on Echo

`logix_test_on_echo` runs a scripted test on a FactoryTalk Logix Echo controller in Run. Each step can write values,
wait, and check expected values, re-reading until they match or `withinMs` runs out. REAL values match within a
small tolerance; give `tolerance` to widen it. It stops at the first failing step (unless `stopOnFailure=false`)
and puts every value it wrote back the way it found it (unless `restore=false`).

Example:

```json
[
  { "name": "start", "set": [{ "tag": "Start_PB", "value": "1" }], "expect": [{ "tag": "Motor_Run", "value": "1" }], "withinMs": 2000 },
  { "name": "stop",  "set": [{ "tag": "Start_PB", "value": "0" }, { "tag": "Stop_PB", "value": "1" }], "expect": [{ "tag": "Motor_Run", "value": "0" }], "withinMs": 2000 }
]
```

A timer preset written in rung text (`TON(T1,1000,0)`) comes out as `?`: Logix keeps it in the tag, so set it with
`logix_set_tag_values` (`T1.PRE`) before downloading.

## GuardLogix

- A program added to the safety task is made a safety program; tags created in it are safety tags.
- Safety instructions are checked like any other; their fixed choices (Emergency Stop, Equivalent - Active High,
  Manual ...) are recognised in any spelling Logix accepts. Each safety instruction has its own data type, e.g.
  `DCS` uses `DCI_STOP` and `ESTOP` uses `EMERGENCY_STOP`.
- Logix refuses changes to safety logic while the project has a safety signature or the safety task is locked. The
  server doesn't create, delete or unlock those.
- Online work with a GuardLogix controller is untested.

## What the SDK can't do

The server can't do these, because the SDK has no call for them:

- test, assemble or cancel accepted online edits
- delete anything directly (the server deletes by rebuilding from L5X, which works offline)
- read or write single members of a tag (the server works around it, see above)
- forces, trends, controller fault logs, clearing a major fault
- firmware updates
- building projects older than v37 (`logix_check_project` checks rungs on any version)

Not used yet, though the SDK has them: source protection and execution locks for routines and AOIs, safety
signatures and safety locks, and storing to or loading from a controller's SD card.
