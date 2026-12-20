# MS-DOS real-mode system memory

Reko names direct accesses to conventional IBM PC hardware, firmware and DOS data during type rewriting. For example, a word at `0000:041A` or `0040:001A` refers to the same keyboard buffer head. A program that flushes pending keystrokes can produce this statement.

```c
biosData.keyboardBufferHead = biosData.keyboardBufferTail;
```

These names describe conventional uses. A program can hook an interrupt, select a different video mode or run on a machine that repurposes an address. Reko does not assume initial values or install extra segments in the image.

## Memory map

Ranges below are inclusive hexadecimal physical addresses. The BIOS and DOS rows group related fields. Reserved holes remain unresolved.

| Address | Name or contents |
| --- | --- |
| 00000–003FF | All 256 entries of `interruptVectors`. A four-byte read gives the far address. The two words give `parts.offset` and `parts.segment`. |
| 00400–00416 | `biosData` serial and parallel port bases, LPT4 or EBDA segment, equipment flags, PCjr keyboard errors, conventional memory size and PS/2 control flags |
| 00417–0043D | Keyboard state, Alt keypad input, queue pointers and 16 buffered key words |
| 0043E–00448 | Floppy recalibration, motor state, timeouts, status and controller results |
| 00449–00466 | Video mode, columns, page size and offset, eight cursor positions, cursor shape, active page, CRT controller port, mode and palette |
| 00467–00473 | Protected-mode return pointer, timer ticks, midnight rollover, Ctrl-Break and warm boot flags |
| 00474–00483 | Hard disk state, printer and serial timeouts, keyboard buffer bounds |
| 00484–0048A | Text rows, character height, video options, switches, VGA settings and display combination |
| 0048B–00497 | Disk controller, media and track state, enhanced keyboard and LED flags |
| 00498–004AB | RTC wait state, LAN adapter flags, saved disk vector and video save table pointer |
| 004B4–004CC | IBM Convertible keyboard NMI flags, key queue and scan codes |
| 004CE–004CF, 004F0–004FF | Day counter and application communication area |
| 00500–00533 | `dosData` print screen, BASIC workspace and vectors, floppy state, POST workspace, dynamic storage and MODE data |
| A0000–AFFFF | `egaVgaMemory` graphics aperture |
| B0000–B7FFF | `monochromeVideoMemory` including MDA and Hercules |
| B8000–BFFFF | `colorVideoMemory` including CGA graphics and color text |
| C0000–C7FFF | `videoBiosWindow` with `videoBiosHeader` signature and size in 512-byte blocks |
| F0000–FFFFF | `systemBiosWindow` including the named subranges below |
| FFA6E–FFE6D | `biosGraphicsFont8x8` for the first 128 character codes |
| FFFF0–FFFFF | `biosIdentification` reset vector, release date and machine model, with the remaining bytes in the system BIOS window |

## Resolution rules

The [DOS implementation](../src/Environments/Msdos/MsdosPlatform.Memory.cs) implements the optional `IPlatformMemory` interface. It handles real-mode addresses and constant segment/offset pairs for 1, 2, 4 and 8 byte accesses. A known field can be read or written in part. Array indices and casts retain the byte displacement and access width. Any overlap with loaded image bytes gives the image priority.

Unknown selectors still follow the normal diagnostic path. Reko does not infer a device from a variable address, assume A20 wrapping, or combine adjacent BIOS fields into one value. It leaves C8000–EFFFF available for configurable option ROMs, adapter RAM, EMS page frames and upper memory blocks. EBDA contents depend on the machine. Hardware accessed through IN and OUT uses a separate I/O address space.

## References

The field locations follow the HelpPC [BIOS and DOS data areas](https://stanislavs.org/helppc/bios_data_area.html) and [interrupt assignments](https://stanislavs.org/helppc/int_table.html). See also the [PC memory map](https://wiki.osdev.org/Memory_Map_%28x86%29), [ROM extension header](https://www.rigacci.org/docs/biblio/online/firmware/romext.htm) and [ROM address compatibility table](https://bitsavers.trailing-edge.com/pdf/ibm/pc/ps2/bios/System_BIOS_for_IBM_PC_XT_AT_Computers_and_Compatibles_198908.pdf#page=89).
