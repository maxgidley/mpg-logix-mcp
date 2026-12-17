# mpg-logix-mcp

A local MCP server that lets Claude work with Allen-Bradley Logix controllers and Studio 5000 Logix Designer
projects, through Rockwell's Logix Designer SDK. It runs on your own PC, next to your licensed Studio 5000, and
talks to Claude over stdio.

With it Claude can:

- **Read a project:** tasks, programs, routines (ladder and structured text), tags and their values, data types,
  Add-On Instructions, the I/O tree.
- **Change a project offline:** new projects, programs, routines, tags, tag values, data types, AOIs, modules,
  ladder rungs, controller type; imports and exports of L5X components; deletions; checks and builds; conversion
  to a newer version, or down to an older one (v37 to v31). GuardLogix safety programs and safety instructions included.
- **Work online:** upload from a controller, go online, read tags (members, elements and bits too), write tags,
  edit rungs online, download, change the controller mode, and run scripted tests on FactoryTalk Logix Echo.

Everything that changes a controller is off until you turn it on, and you approve each change in a form first (see
[Safety](#safety)).

**New to this?** The [Quick Start Guide (PDF)](docs/Quick_Start_MPG_Logix_MCP.pdf) walks through installing the
SDK, running the installer and connecting Claude, step by step.

## Requirements

- Windows x64
- A licensed **Studio 5000 Logix Designer**, v31 or later (the SDK works with v31 and later; building a project
  needs v37 or later)
- The **Logix Designer SDK 2.02.00**, from Rockwell's Product Compatibility and Download Center (search "SDK").
  It installs the `LdSdkService` service and the client package
  `RockwellAutomation.LogixDesigner.CSClient.2.2.1109.nupkg` (2.2.1109 is the package version of SDK 2.02.00)
- **.NET 10 SDK** ([download](https://dotnet.microsoft.com/download/dotnet/10.0))
- **Claude Code** or **Claude Desktop**
- For online work without real hardware: **FactoryTalk Logix Echo**

Rockwell's SDK client is licensed per machine and is never stored in this repository. Each PC builds against its
own copy, from `C:\Users\Public\Documents\Studio 5000\Logix Designer SDK\dotnet`.

## Install

From PowerShell, with Claude closed:

```powershell
git clone https://github.com/maxgidley/mpg-logix-mcp.git
cd mpg-logix-mcp
.\install.ps1
```

It checks the PC, runs the tests, builds the server against your SDK, installs it to
`%LOCALAPPDATA%\mpg-logix-mcp\server`, registers it with Claude Code for your user, and prints the setting for
Claude Desktop. Run it again after an update.

To allow controller changes from the start, add `-EnableLiveWrites` and/or `-EnableDownload`; `-SkipApprovalPrompt` turns
off the approval form (see [Settings](#settings)).
To work with real controllers rather than only Logix Echo, set `MPG_LOGIX_ECHO_ONLY=0` in the registration.
If PowerShell refuses to run scripts, use `powershell -ExecutionPolicy Bypass -File .\install.ps1`.

Then restart Claude and ask it to run `logix_status`: it reports the SDK service, your Logix Designer versions,
Echo, and what the server is allowed to do.

### Registering by hand

Claude Code:

```powershell
claude mcp add mpg-logix --scope user -- "$env:LOCALAPPDATA\mpg-logix-mcp\server\mpg-logix-mcp.exe"
```

Claude Desktop, in `claude_desktop_config.json` under `"mcpServers"`:

```json
"mpg-logix": {
  "command": "C:\\Users\\<you>\\AppData\\Local\\mpg-logix-mcp\\server\\mpg-logix-mcp.exe",
  "env": { }
}
```

## Settings

Environment variables in the server registration (`-e NAME=1` with `claude mcp add`, or the `env` block in Claude
Desktop). Restart Claude after a change.

| Variable | Default | Effect |
|---|---|---|
| `MPG_LOGIX_ENABLE_LIVE_WRITES` | off | Allows tag writes, online rung edits that are accepted or finalized, controller mode changes, and tests on Echo |
| `MPG_LOGIX_ENABLE_DOWNLOAD` | off | Allows downloading a project to a controller |
| `MPG_LOGIX_ECHO_ONLY` | on | Limits online work (going online, uploads, downloads) to FactoryTalk Logix Echo on this PC. Set it to `0` to work with real controllers |
| `MPG_LOGIX_SKIP_APPROVAL_PROMPT` | off | Turns off the approval form (see [Safety](#safety)). Downloads, mode changes and accepted or finalized online edits then go back to a two-call confirmation token, and tag writes and tests run without asking. The settings above still apply |
| `MPG_LOGIX_WORK_DIR` | `%LOCALAPPDATA%\mpg-logix-mcp\work` | Where working copies of opened projects are kept |

## Safety

- **Your project files are never changed** unless you ask. Every project is opened from a private working copy;
  changes reach a file only through `logix_save_project`, and replacing an existing file makes a backup first.
- **Only Logix Echo, unless you say otherwise.** By default the server goes online with, uploads from and
  downloads to FactoryTalk Logix Echo controllers on this PC only: the path must use the `EmulateEthernet` driver to a
  local address, and the device there must identify itself as an Echo controller. Real controllers need
  `MPG_LOGIX_ECHO_ONLY=0`, and `logix_status` then says so. `logix_test_on_echo` runs on Echo only, whatever the
  setting.
- **Nothing touches a controller while the settings are off.** Reading tags, uploading and going online are always
  allowed; writing, online edits, downloads and mode changes are not.
- **You approve every controller change in a form.** Before a download, mode change, tag write, test, online rung
  edit that is accepted or finalized, or tag created on a controller, Claude Code shows an "APPROVAL NEEDED" form with
  what will happen. Type your name and tick Approve to go ahead; Decline, Cancel or an empty name stops it and nothing
  is changed. The form waits 10 minutes. Your name goes in the activity log with the action.
- **Without the form, the riskiest steps take two calls.** With `MPG_LOGIX_SKIP_APPROVAL_PROMPT=1`, or in an MCP
  client that can't show forms, downloads, mode changes and accepted or finalized online edits go back to two calls:
  the first only describes what would happen and returns a token; the second, with that token and the same request,
  does it. A token works once, for that request only, for 2 minutes. Claude is told to show you the summary and wait
  for your approval. Tag writes and tests then run without asking. `logix_status` shows which way it works.
- **Online rung edits are pending by default**: they stay in the project on your PC until you finalize them.
- **Every controller action is logged** in `%LOCALAPPDATA%\mpg-logix-mcp\activity.log`: time, user, action,
  controller path, project and details (tag writes with before and after values, and who approved).

See [docs/working-online.md](docs/working-online.md) for online work, and the limits of the SDK.

## Tools

| Tool | What it does |
|---|---|
| **Project** | |
| `logix_status` | SDK service, installed Logix Designer versions, Echo, which controller actions are allowed |
| `logix_open_project` / `logix_close_project` | Open a .ACD (through the SDK, 1–2 min) or .L5X (seconds) from a working copy; close it |
| `logix_new_project` | New .ACD: controller type, version, name, IP address, chassis size, MainTask/MainProgram |
| `logix_save_project` | Save as .ACD or .L5X; replacing a file needs `overwrite=true` and makes a backup first |
| `logix_export_l5x` / `logix_import_l5x` | Export the project or one component; import an AOI, data type, routine, program or tag with what it depends on |
| `logix_convert_project` | Convert to a newer Logix Designer version, written to a new .ACD |
| `logix_downgrade_project` | Take a project down to an older version (v37 to v31), written to a new .ACD; refuses what the older version cannot hold, and compares the result with the source. See [Downgrading](docs/downgrading.md) |
| `logix_change_controller_type` | Another controller of the same version, e.g. L85E to L83E |
| **Browse** | |
| `logix_project_summary` | Controller, tasks, programs and routines |
| `logix_get_routine` | Ladder rungs or structured text, a page at a time |
| `logix_find_tags` / `logix_get_tag` | Tag search, and one tag's full offline value |
| `logix_list_datatypes` / `logix_get_datatype` | User-defined data types and their members |
| `logix_list_aois` / `logix_get_aoi` | Add-On Instructions: parameters, local tags, logic |
| `logix_list_modules` | The I/O tree from the controller down |
| `logix_list_controller_types` | Controller types per installed Logix Designer version |
| `logix_find_module_profiles` | Installed module profiles: catalog numbers, revisions, ports |
| **Edit offline** | |
| `logix_add_program` / `logix_add_routine` | Programs (scheduled in a task, safety programs in the safety task) and routines |
| `logix_create_tags` / `logix_set_tag_values` | Tags, arrays and aliases; offline values of tags, members and elements |
| `logix_create_datatype` | New or replaced user-defined data type |
| `logix_create_aoi` / `logix_edit_aoi` | Add-On Instructions: parameters, local tags, ladder or ST logic; calls that would break are listed first |
| `logix_edit_rungs` | Insert, replace or delete rungs, creating the tags they need; every tag, instruction and JSR target is checked first |
| `logix_add_module` / `logix_copy_modules` | Modules from their profiles, by slot or IP address; copies with their configuration |
| `logix_delete` | Tags, routines, programs, tasks, data types, AOIs, modules; refuses anything still in use and says where |
| `logix_check_project` | Checks every rung for missing tags, instructions, routines and wrong AOI operands; any version |
| `logix_build` | Full build (verify) through the SDK; v37 and later |
| **Online** | |
| `logix_upload` | Upload what a controller holds, with its tag values, into a new .ACD and open it |
| `logix_go_online` / `logix_go_offline` / `logix_online_status` | Connection, controller mode, the device at the path |
| `logix_read_tags` | Live values: whole tags, members, elements, bits, strings, aliases followed |
| `logix_write_tags` | Write tags; members, elements and bits with `rewriteWholeTag=true` *(live writes, approval)* |
| `logix_edit_rungs` (online) | Pending by default; `finalize` runs at once, `accept` waits for testing in Studio *(live writes, approval)* |
| `logix_online_edits` | Online edits in progress: pending, and accepted ones waiting in Studio |
| `logix_download` | Download, switching the controller to Program first if needed, optionally then to Run *(download, approval)* |
| `logix_set_mode` | Run, Program or Test *(live writes, approval)* |
| `logix_test_on_echo` | Scripted test on Echo: write, wait, check; reports pass/fail and puts the values back *(live writes, approval)* |

## Development

```powershell
dotnet build
dotnet test
```

`src/MpgLogix.Core` is plain .NET (L5X reading and editing, planners, rung checks, tag layouts) and is unit-tested
without Studio 5000. `src/MpgLogix.Server` is the MCP server and the only part that uses the SDK. Build against
another SDK client version with `-p:RockwellSdkVersion=<version>`.

## Licence

MIT. See [NOTICE.md](NOTICE.md) for third-party notices.
