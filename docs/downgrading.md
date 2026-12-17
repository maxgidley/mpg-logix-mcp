# Downgrading a project

`logix_downgrade_project` takes a project down to an older Logix Designer major revision, from v37 as far as v31,
and writes it to a new .ACD. The source file is never changed. The result becomes the open project.

Logix Designer has no save-as-older-version, so the server does it through L5X:

1. The project is exported to L5X.
2. It is checked: can the older version hold it? If not, nothing is written and the reason is given.
3. It is rewritten one version at a time (below).
4. It is imported into the older version. If Logix Designer refuses, the server imports the parts one by one to get
   Logix Designer's own error log, and returns it with the rewritten L5X kept beside the target file
   (`<name>.failed.L5X`).
5. The result is compared with what was imported: programs, routines, every rung's text, AOIs, tags, modules, tasks,
   and data types that were left out or tags whose type changed.

The firmware and software revision numbers come from an empty project the server creates in the older version for the
same controller type, so they always match what is installed.

## What changes at each version

| Step | Changes |
|---|---|
| v37 to v36 | DataExchangeIds removed; OPC UA settings and the `OPCUA_SERVER_ADDRESS` type removed; safety output connections get their RPI (the safety task period) |
| v36 to v35 | `OpcUaAccess` removed from tags; ladder instructions renamed back: MOVE to MOV, EQ to EQU, NE to NEQ, GT to GRT, GE to GEQ, LT to LES, LE to LEQ, LIMIT to LIM, SQRT to SQR, TRUNC to TRN, EXPT to XPY, ACOS to ACS, ASIN to ASN, ATAN to ATN, TO_BCD to TOD, BCD_TO to FRD |
| v35 to v34, v34 to v33 | Version numbers only |
| v33 to v32 | `AutoDiagsEnabled` and the controller's `WebServerEnabled` removed; all-zero values of module I/O tags left for the profile to create; `STRING_16` and `STRING_32` become user-defined |
| v32 to v31 | Version numbers only |

## What it refuses or warns about

- **Equipment phases below v32 on a 5580 or 5380 controller.** At v31 only the 5570 family (1756-L7x, 1756-L7xS) has
  them. Change the controller type first (its built-in Ethernet devices then need a 1756-EN2T), or stop at v32.
- **Drive datalinks below v33.** Logix Designer v32 and older do not take the I/O types drive profiles generate for
  their datalinks; those drives come back with their base I/O types. Check every member the logic uses, and the
  datalinks in Studio.
- **Function block and SFC routines** are not renamed; only ladder rung text is.
- **Safety projects** need the safety signature generated again.

## Always check in Studio

The SDK does not check rung text when it imports: an instruction the older version does not have is accepted
silently. Open the result in Studio and run Verify before using it.

The rules were worked out on real projects taken down one version at a time and compared with projects made natively
in the older version. A project using features those projects did not have may meet a difference no rule covers;
Logix Designer's error log then says what it is.
