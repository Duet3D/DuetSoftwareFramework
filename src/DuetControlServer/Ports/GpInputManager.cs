using System;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;

namespace DuetControlServer.Ports;

/// <summary>
/// The general-purpose inputs a machine has
/// </summary>
/// <remarks>
/// Ported from RepRapFirmware's <c>GpInputPort</c>. A physical input is a pin an expansion board
/// watches under a <see cref="RemoteInputHandle.TypeGpIn"/> handle and reports when it changes,
/// which <c>ExpansionBoardManager</c> writes to <c>sensors.gpIn[]</c>. A virtual input follows a
/// Z probe or a filament monitor and has no pin at all
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="linkInterface">Link interface, for the input monitors</param>
public sealed class GpInputManager(Model.ObjectModel model, LinkInterface linkInterface) : IRemoteDeviceSet<GpInputPort>
{
    /// <summary>
    /// Shortest interval between two reports of an input changing (in ms)
    /// </summary>
    /// <remarks>RepRapFirmware's <c>MinimumGpinReportInterval</c></remarks>
    public const ushort MinimumReportInterval = 30;

    /// <summary>
    /// What a virtual input follows
    /// </summary>
    public enum VirtualSource
    {
        /// <summary>The triggered state of a Z probe (<c>probeN</c>)</summary>
        Probe,

        /// <summary>The switch of a filament monitor (<c>fmN.switch</c>)</summary>
        FilamentSwitch,

        /// <summary>The motion of a filament monitor (<c>fmN.motion</c>)</summary>
        FilamentMotion
    }

    /// <summary>
    /// A virtual input's source, its number and whether its state is inverted
    /// </summary>
    /// <param name="Source">What the input follows</param>
    /// <param name="Number">Probe or extruder number</param>
    /// <param name="Inverted">Whether the input is active when the source is not</param>
    public readonly record struct VirtualInput(VirtualSource Source, int Number, bool Inverted);

    /// <inheritdoc/>
    /// <remarks>An input is released before it is reassigned (<c>GpInputPort::Configure</c>)</remarks>
    public PortRelease Release => PortRelease.BeforeReassigning;

    /// <summary>
    /// Find an input by number
    /// </summary>
    /// <param name="inputNumber">The number</param>
    /// <returns>The input, or null if there is none</returns>
    /// <remarks>The caller must hold the object model lock</remarks>
    public GpInputPort? Find(int inputNumber) => inputNumber >= 0 ? model.Sensors.GpIn.GetAt(inputNumber) : null;

    /// <inheritdoc/>
    /// <remarks>A virtual input's port names no board, so it holds no pin to release</remarks>
    public string? PortOf(GpInputPort input) => input.Port;

    /// <summary>
    /// Take an input out of the object model
    /// </summary>
    /// <param name="inputNumber">The number</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public void Remove(int inputNumber) => model.Sensors.GpIn.ClearAt(inputNumber);

    /// <summary>
    /// Make room for an input in the object model
    /// </summary>
    /// <param name="inputNumber">The number</param>
    /// <returns>The input</returns>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public GpInputPort Create(int inputNumber) => model.Sensors.GpIn.SetAt(inputNumber, new GpInputPort());

    /// <summary>
    /// The handle an input is monitored under
    /// </summary>
    /// <param name="inputNumber">The input</param>
    /// <returns>The handle</returns>
    /// <remarks>Major is the input number and minor is unused, as in <c>GpInputPort::Configure</c></remarks>
    public static RemoteInputHandle HandleFor(int inputNumber)
    {
        RemoteInputHandle handle = default;
        handle.Type = (byte)RemoteInputHandle.TypeGpIn;
        handle.Major = (byte)inputNumber;
        handle.Minor = 0;
        return handle;
    }

    /// <inheritdoc/>
    /// <remarks><c>CanInterface::DeleteHandle</c></remarks>
    public async ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
        => (await InputMonitors.DeleteAsync(linkInterface, claim.Board, HandleFor(claim.Number), cancellationToken)).ToMessage();

    /// <summary>
    /// Ask a board to watch an input's pin
    /// </summary>
    /// <param name="claim">The input's pin on its board</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said, whose extra byte is the pin's state</returns>
    /// <remarks><c>CanInterface::CreateHandle</c> with no threshold, as a digital input</remarks>
    public Task<CanResponse> SendCreateAsync(PortClaim claim, CancellationToken cancellationToken)
    {
        CanMessageCreateInputMonitorV1 message = new()
        {
            Handle = HandleFor(claim.Number),
            Threshold = 0,
            MinInterval = MinimumReportInterval
        };
        CanText.SetString(message.PinName, claim.Port);
        return linkInterface.SendCanMessageAsync(claim.Board, in message, CanMessageType.StandardReply,
                                                 cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Ask a board for the names of an input's pin
    /// </summary>
    /// <param name="claim">The input's pin on its board</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said, whose extra byte is the pin's state</returns>
    /// <remarks><c>CanInterface::GetHandlePinName</c></remarks>
    public Task<CanResponse> SendReturnPinNameAsync(PortClaim claim, CancellationToken cancellationToken)
    {
        CanMessageChangeInputMonitorV1 message = new()
        {
            Handle = HandleFor(claim.Number),
            Param = 0,
            Action = CanMessageChangeInputMonitorV1.ActionReturnPinName
        };
        return linkInterface.SendCanMessageAsync(claim.Board, in message, CanMessageType.StandardReply,
                                                 cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Read the name of a virtual input
    /// </summary>
    /// <param name="port">Reduced port name</param>
    /// <param name="input">Receives what the input follows</param>
    /// <param name="error">Receives why the name is refused, or null</param>
    /// <returns>True if the name is a virtual input's, whether or not it is valid</returns>
    /// <remarks>
    /// <c>GpInputPort::Configure</c>: any number of '!', then <c>probeN</c> or <c>fmN.switch</c> or
    /// <c>fmN.motion</c>. A name that starts like one but does not finish like one is refused rather than
    /// taken for a pin
    /// </remarks>
    public static bool TryParseVirtual(string port, out VirtualInput input, out string? error)
    {
        input = default;
        error = null;

        bool inverted = false;
        int start = 0;
        while (start < port.Length && port[start] == '!')
        {
            inverted = !inverted;
            start++;
        }
        ReadOnlySpan<char> name = port.AsSpan(start);

        if (name.StartsWith("fm") && name.Length > 2 && char.IsAsciiDigit(name[2]))
        {
            ReadOnlySpan<char> suffix = ReadNumber(name[2..], out int extruder);
            bool isMotion = suffix.SequenceEqual(".motion");
            if (extruder >= MotionLimits.MaxExtruders || (!isMotion && !suffix.SequenceEqual(".switch")))
            {
                error = "Invalid filament monitor input name";
                return true;
            }
            input = new VirtualInput(isMotion ? VirtualSource.FilamentMotion : VirtualSource.FilamentSwitch, extruder, inverted);
            return true;
        }

        if (name.StartsWith("probe") && name.Length > 5 && char.IsAsciiDigit(name[5]))
        {
            ReadOnlySpan<char> suffix = ReadNumber(name[5..], out int probeNumber);
            if (probeNumber >= RemoteProbes.MaxProbes || !suffix.IsEmpty)
            {
                error = "Invalid Z probe input name";
                return true;
            }
            input = new VirtualInput(VirtualSource.Probe, probeNumber, inverted);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Read the leading digits of a name, saturating rather than overflowing
    /// </summary>
    private static ReadOnlySpan<char> ReadNumber(ReadOnlySpan<char> text, out int number)
    {
        number = 0;
        int index = 0;
        while (index < text.Length && char.IsAsciiDigit(text[index]))
        {
            number = (int)Math.Min((long)number * 10 + (text[index] - '0'), int.MaxValue);
            index++;
        }
        return text[index..];
    }

    /// <summary>
    /// The state of a virtual input
    /// </summary>
    /// <param name="model">Object model</param>
    /// <param name="input">What the input follows</param>
    /// <returns>True if the input is active</returns>
    /// <remarks>
    /// <c>GpInputPort::GetState</c>. The caller must hold the object model lock.
    /// TODO follow a filament monitor's switch or motion once filament monitors are ported (M591)
    /// </remarks>
    public static bool GetState(DuetAPI.ObjectModel.ObjectModel model, VirtualInput input)
    {
        bool active = input.Source == VirtualSource.Probe && IsTriggered(model.Sensors.Probes.GetAt(input.Number));
        return active != input.Inverted;
    }

    /// <summary>
    /// Bring the inputs that follow a probe into step with it
    /// </summary>
    /// <param name="model">Object model</param>
    /// <param name="probeNumber">The probe</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public static void FollowProbe(DuetAPI.ObjectModel.ObjectModel model, int probeNumber)
    {
        for (int inputNumber = 0; inputNumber < model.Sensors.GpIn.Count; inputNumber++)
        {
            if (model.Sensors.GpIn[inputNumber] is GpInputPort { Port: string port } gpIn
                && TryParseVirtual(port, out VirtualInput input, out _)
                && input.Source == VirtualSource.Probe && input.Number == probeNumber)
            {
                gpIn.Value = GetState(model, input) ? 1.0f : 0.0f;
            }
        }
    }

    /// <summary>
    /// Whether a probe reads as triggered
    /// </summary>
    /// <remarks>RepRapFirmware's <c>ZProbe::Stopped</c>, which compares the reading with the threshold</remarks>
    private static bool IsTriggered(Probe? probe)
        => probe is not null && probe.Value.Count > 0 && probe.Value[0] >= probe.Threshold;
}
