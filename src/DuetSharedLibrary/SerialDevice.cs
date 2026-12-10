using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DuetSharedLibrary;

/// <summary>
/// Driver for a serial device (e.g. /dev/ttyACM0) that reads from and writes to the tty directly.
/// Every call ends up in the kernel on the calling thread, so there is no I/O thread and no latency
/// from handing requests over to one
/// </summary>
public sealed class SerialDevice : IDisposable
{
    private const int EINTR = 4, EAGAIN = 11;

    private int _fd = -1;

    /// <summary>
    /// Path to the device node
    /// </summary>
    public string DevNode { get; }

    /// <summary>
    /// Whether the device is open
    /// </summary>
    public bool IsOpen => _fd >= 0;

    /// <summary>
    /// Constructor of this class. This does not open the device yet
    /// </summary>
    /// <param name="devNode">Path to the device node (e.g. /dev/ttyACM0)</param>
    public SerialDevice(string devNode) => DevNode = devNode;

    /// <summary>
    /// Open the device for exclusive access, put it into raw mode (115200 8N1, no flow control) and assert DTR.
    /// RTS is left as the kernel sets it
    /// </summary>
    /// <exception cref="InvalidOperationException">Device is already open</exception>
    /// <exception cref="IOException">Device could not be initialized</exception>
    public unsafe void Open()
    {
        if (IsOpen)
        {
            throw new InvalidOperationException($"Serial device '{DevNode}' is already open");
        }

        int fd = Interop.open(DevNode, FileOpenFlags.O_RDWR | FileOpenFlags.O_NOCTTY | FileOpenFlags.O_NONBLOCK | FileOpenFlags.O_CLOEXEC);
        if (fd < 0)
        {
            throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot open serial device '{DevNode}'");
        }

        try
        {
            if (Interop.ioctl(fd, (uint)TerminalRequest.TIOCEXCL, IntPtr.Zero) < 0)
            {
                throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot get exclusive access to serial device '{DevNode}'");
            }

            termios settings;
            if (Interop.ioctl(fd, (uint)TerminalRequest.TCGETS, new IntPtr(&settings)) < 0)
            {
                throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot get settings of serial device '{DevNode}'");
            }

            // HUPCL is left as it is, so closing the device drops DTR again
            settings.c_iflag = 0;
            settings.c_oflag = 0;
            settings.c_lflag = 0;
            settings.c_cflag &= ~(uint)(TerminalControlFlags.CBAUD | TerminalControlFlags.CSIZE | TerminalControlFlags.CSTOPB | TerminalControlFlags.PARENB | TerminalControlFlags.PARODD | TerminalControlFlags.CRTSCTS);
            settings.c_cflag |= (uint)(TerminalControlFlags.B115200 | TerminalControlFlags.CS8 | TerminalControlFlags.CREAD | TerminalControlFlags.CLOCAL);
            settings.c_cc[(int)TerminalControlCharacter.VMIN] = 1;
            settings.c_cc[(int)TerminalControlCharacter.VTIME] = 0;
            if (Interop.ioctl(fd, (uint)TerminalRequest.TCSETS, new IntPtr(&settings)) < 0)
            {
                throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot configure serial device '{DevNode}'");
            }

            // The kernel raises DTR when the device is opened, but only if the tty had a baud rate set at that point
            int lines = (int)ModemLines.TIOCM_DTR;
            if (Interop.ioctl(fd, (uint)TerminalRequest.TIOCMBIS, new IntPtr(&lines)) < 0)
            {
                throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot assert DTR on serial device '{DevNode}'");
            }
        }
        catch
        {
            Interop.close(fd);
            throw;
        }
        _fd = fd;
    }

    /// <summary>
    /// Close the device if it is open
    /// </summary>
    public void Close()
    {
        if (_fd >= 0)
        {
            Interop.close(_fd);
            _fd = -1;
        }
    }

    /// <summary>
    /// Read whatever data is available, waiting for the first byte if there is none yet
    /// </summary>
    /// <param name="buffer">Buffer to read into</param>
    /// <param name="timeout">Maximum time to wait for data in milliseconds</param>
    /// <returns>Number of bytes read or 0 if no data arrived in time</returns>
    /// <exception cref="InvalidOperationException">Device is not open</exception>
    /// <exception cref="IOException">Read failed or the device has gone</exception>
    public unsafe int Read(Span<byte> buffer, int timeout)
    {
        int fd = GetFileDescriptor();
        long deadline = Environment.TickCount64 + timeout;
        fixed (byte* ptr = buffer)
        {
            while (WaitFor(fd, PollFlags.POLLIN, deadline))
            {
                int bytesRead = Interop.read(fd, new IntPtr(ptr), buffer.Length);
                if (bytesRead > 0)
                {
                    return bytesRead;
                }
                if (bytesRead == 0)
                {
                    throw new IOException($"Serial device '{DevNode}' has been disconnected");
                }

                int errno = Marshal.GetLastWin32Error();
                if (errno is not (EINTR or EAGAIN))
                {
                    throw new IOException($"Error {errno}. Cannot read from serial device '{DevNode}'");
                }
            }
        }
        return 0;
    }

    /// <summary>
    /// Write data to the device. This returns as soon as the kernel has taken all of it
    /// </summary>
    /// <param name="data">Data to write</param>
    /// <param name="timeout">Maximum time to wait for the kernel to accept the data in milliseconds</param>
    /// <exception cref="InvalidOperationException">Device is not open</exception>
    /// <exception cref="IOException">Write failed or the device has gone</exception>
    /// <exception cref="TimeoutException">Data could not be written in time</exception>
    public unsafe void Write(ReadOnlySpan<byte> data, int timeout)
    {
        int fd = GetFileDescriptor();
        long deadline = Environment.TickCount64 + timeout;
        fixed (byte* ptr = data)
        {
            int totalWritten = 0;
            while (totalWritten < data.Length)
            {
                int bytesWritten = Interop.write(fd, new IntPtr(ptr + totalWritten), data.Length - totalWritten);
                if (bytesWritten >= 0)
                {
                    totalWritten += bytesWritten;
                }
                else
                {
                    int errno = Marshal.GetLastWin32Error();
                    if (errno == EAGAIN)
                    {
                        if (!WaitFor(fd, PollFlags.POLLOUT, deadline))
                        {
                            throw new TimeoutException($"Timeout while writing to serial device '{DevNode}' ({totalWritten} of {data.Length} bytes written)");
                        }
                    }
                    else if (errno != EINTR)
                    {
                        throw new IOException($"Error {errno}. Cannot write to serial device '{DevNode}'");
                    }
                }
            }
        }
    }

    /// <summary>
    /// Wait for the device to be disconnected. It remains open, so it still has to be closed afterwards
    /// </summary>
    /// <param name="timeout">Maximum time to wait in milliseconds</param>
    /// <returns>True if the device has been disconnected, false on timeout</returns>
    /// <exception cref="InvalidOperationException">Device is not open</exception>
    /// <exception cref="IOException">Operation failed</exception>
    public unsafe bool WaitForDisconnect(int timeout)
    {
        // POLLHUP and POLLERR are reported even though no events are requested
        PollFd pollData = new() { Fd = GetFileDescriptor() };
        long deadline = Environment.TickCount64 + timeout;
        while (true)
        {
            int result = Interop.poll(new IntPtr(&pollData), 1, (int)Math.Max(deadline - Environment.TickCount64, 0));
            if (result >= 0)
            {
                return result > 0;
            }

            int errno = Marshal.GetLastWin32Error();
            if (errno != EINTR)
            {
                throw new IOException($"Error {errno}. Cannot poll serial device '{DevNode}'");
            }
        }
    }

    /// <summary>
    /// Discard data that has been received but not read yet
    /// </summary>
    /// <exception cref="InvalidOperationException">Device is not open</exception>
    /// <exception cref="IOException">Operation failed</exception>
    public void DiscardInput() => Discard(TerminalQueue.TCIFLUSH);

    /// <summary>
    /// Discard data that has been written but not transmitted yet
    /// </summary>
    /// <exception cref="InvalidOperationException">Device is not open</exception>
    /// <exception cref="IOException">Operation failed</exception>
    public void DiscardOutput() => Discard(TerminalQueue.TCOFLUSH);

    private void Discard(TerminalQueue queue)
    {
        if (Interop.ioctl(GetFileDescriptor(), (uint)TerminalRequest.TCFLSH, (ulong)queue) < 0)
        {
            throw new IOException($"Error {Marshal.GetLastWin32Error()}. Cannot discard data of serial device '{DevNode}'");
        }
    }

    private int GetFileDescriptor() => IsOpen ? _fd : throw new InvalidOperationException($"Serial device '{DevNode}' is not open");

    /// <summary>
    /// Wait for the device to become readable or writable
    /// </summary>
    /// <param name="fd">File descriptor of the device</param>
    /// <param name="flag">Event to wait for</param>
    /// <param name="deadline">Tick count at which to give up</param>
    /// <returns>True if the event occurred, false on timeout</returns>
    private unsafe bool WaitFor(int fd, PollFlags flag, long deadline)
    {
        PollFd pollData = new() { Fd = fd, Events = (short)flag };
        while (true)
        {
            pollData.REvents = 0;
            int result = Interop.poll(new IntPtr(&pollData), 1, (int)Math.Max(deadline - Environment.TickCount64, 0));
            if (result == 0)
            {
                return false;
            }
            if (result > 0)
            {
                // A hangup still reports POLLIN as long as received data is left to read
                if ((pollData.REvents & (short)flag) == 0)
                {
                    throw new IOException($"Serial device '{DevNode}' has been disconnected");
                }
                return true;
            }

            int errno = Marshal.GetLastWin32Error();
            if (errno != EINTR)
            {
                throw new IOException($"Error {errno}. Cannot poll serial device '{DevNode}'");
            }
        }
    }

    /// <summary>
    /// Finalizer
    /// </summary>
    ~SerialDevice() => Close();

    /// <summary>
    /// Close the device
    /// </summary>
    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }
}
