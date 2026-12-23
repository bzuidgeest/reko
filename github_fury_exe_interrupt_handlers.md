# FURY.EXE scanner misses DOS interrupt handlers and their callees

Load the DOS version of *Fury of the Furries* at 0800 and scan with
procedure discovery disabled. Reko finds 374 procedures, 238 in 0800.
The listing renders the following interrupt entry points as data.

| Vector | Entry point | How FURY installs it |
| --- | --- | --- |
| 08h | 1B53:0000 | Sets DS:DX directly starting at 0800:EBE7 |
| 09h | 0800:FBE1 | Keyboard handler from the table at 20F0:00B4 |
| 1Ch | 0800:0892 | Timer callback from the same table |
| 00h through 07h | 0800:FCF6 | Shared IRET stub from the same table |

The code at 0800:EC3B saves the previous vectors and loops over 29 words.
For nonzero offsets it calls INT 21h with AH = 25h, AL = vector number
and DS:DX pointing at the handler. These registrations give the scanner
entry points even though there is no ordinary call to each handler.

## Reproduction and secondary issue

In a copy of the project, declare the four addresses as procedures and
rescan. The listing now shows far calls at 0800:08AF, 1B53:0114 and
1B53:0155 to 85D3:32BF. That routine saves DS, sets DS to CS, calls
85D3:34D2, restores DS and returns with RETF.

The procedure count rises to 409, but some results are spurious.
At 85D3:3B74 the code masks BL with 0Fh and subtracts 0Bh. Only
indices 0 through 4 can pass the unsigned comparison against 5.
Reko reads a sixth jump-table word at 85D3:3B96. The bytes 8A 5C
begin an instruction at a real branch target. Interpreting them as
the offset 5C8A sends the scanner into zero-filled storage at
89CF:1CCA. A similar overlap occurs at 85D3:37B7.

A regression test for DOS vector registration should check for the
handler addresses and the calls to 85D3:32BF. A separate jump-table
test should ensure that 85D3:5C8A is excluded.
