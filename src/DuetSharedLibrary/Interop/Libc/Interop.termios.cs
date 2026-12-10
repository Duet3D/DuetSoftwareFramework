using System;
using System.Runtime.InteropServices;

#pragma warning disable IDE1006 // Naming Styles

// Terminal uAPI of the kernel as used via ioctl. This is the kernel's own struct termios and not the
// larger one of the C library, so the layout does not depend on glibc or musl. The values are those of
// the generic architectures (arm, arm64, x86, riscv)
internal enum TerminalRequest : uint
{
    TCGETS = 0x5401,
    TCSETS = 0x5402,
    TCFLSH = 0x540B,
    TIOCEXCL = 0x540C,
    TIOCMBIS = 0x5416
}

#pragma warning disable CS8981 // Lower-case type name
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct termios
{
    public uint c_iflag;
    public uint c_oflag;
    public uint c_cflag;
    public uint c_lflag;
    public byte c_line;
    public fixed byte c_cc[19];
}
#pragma warning restore CS8981

[Flags]
internal enum TerminalControlFlags : uint
{
    B115200 = 0x1002,
    CBAUD = 0x100F,
    CS8 = 0x30,
    CSIZE = 0x30,
    CSTOPB = 0x40,
    CREAD = 0x80,
    PARENB = 0x100,
    PARODD = 0x200,
    CLOCAL = 0x800,
    CRTSCTS = 0x80000000
}

internal enum TerminalControlCharacter
{
    VTIME = 5,
    VMIN = 6
}

internal enum TerminalQueue : ulong
{
    TCIFLUSH = 0,
    TCOFLUSH = 1
}

internal enum ModemLines
{
    TIOCM_DTR = 0x02
}

#pragma warning restore IDE1006 // Naming Styles
