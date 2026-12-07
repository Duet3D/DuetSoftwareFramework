using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Ports;
using Microsoft.Extensions.Logging;
using DuetControlServer.Model;

namespace DuetControlServer.Spindles;

/// <summary>
/// The spindles a machine has, and what they are asked to turn at
/// </summary>
/// <remarks>
/// <para>
/// Ported from RepRapFirmware's <c>Spindle</c>. A spindle is not a device on the CAN bus - CANlib has
/// no spindle message at all - so it is built out of up to three general-purpose outputs, exactly as
/// RepRapFirmware builds one out of three <c>IoPort</c>s: a PWM output that sets the speed, an on/off
/// (or forward) output that starts it, and a direction (or reverse) output.
/// </para>
/// <para>
/// A spindle is an entry in a fixed table whose settings outlive its ports, so as a set of devices
/// what is created and deleted is the spindle's ports, not the spindle
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="gpioManager">The outputs a spindle is driven through</param>
/// <param name="logger">Logger</param>
public sealed class SpindleManager(Model.ObjectModel model, GpioManager gpioManager,
                                   ILogger<SpindleManager> logger) : IRemoteDeviceSet<Spindle>
{
    /// <summary>
    /// Highest spindle number a machine may have
    /// </summary>
    /// <remarks>CANlib's <c>MaxSpindles</c>, through the CAN message schema</remarks>
    public const int MaxSpindles = CanLimits.MaxSpindles;

    /// <summary>
    /// How many ports a spindle may have
    /// </summary>
    /// <remarks><c>Spindle::Configure</c> assigns its PWM, on/off and direction ports</remarks>
    public const int MaxPorts = 3;

    /// <summary>Lowest RPM a new spindle is configured for</summary>
    /// <remarks>RepRapFirmware's <c>DefaultMinSpindleRpm</c></remarks>
    public const int DefaultMinRpm = 60;

    /// <summary>RPM a new spindle turns at with full PWM</summary>
    /// <remarks>RepRapFirmware's <c>DefaultMaxSpindleRpm</c></remarks>
    public const int DefaultMaxRpm = 10000;

    /// <summary>Lowest PWM of a new spindle</summary>
    /// <remarks>RepRapFirmware's <c>DefaultMinSpindlePwm</c></remarks>
    public const float DefaultMinPwm = 0.0f;

    /// <summary>Highest PWM of a new spindle</summary>
    /// <remarks>RepRapFirmware's <c>DefaultMaxSpindlePwm</c></remarks>
    public const float DefaultMaxPwm = 1.0f;

    /// <summary>PWM of a new spindle while it is stopped</summary>
    /// <remarks>RepRapFirmware's <c>DefaultIdleSpindlePwm</c></remarks>
    public const float DefaultIdlePwm = 0.0f;

    /// <summary>
    /// The outputs one spindle is driven through
    /// </summary>
    /// <param name="Pwm">Output that sets the speed, or -1 if it has none</param>
    /// <param name="OnOff">Output that starts it or turns it forward, or -1 if it has none</param>
    /// <param name="Reverse">Output that reverses it, or -1 if it has none</param>
    private readonly record struct SpindlePorts(int Pwm, int OnOff, int Reverse);

    /// <summary>
    /// The outputs a spindle is driven through, numbered from how many ports <c>spindles[].port</c> names
    /// </summary>
    private static SpindlePorts PortsFor(Spindle spindle, int spindleNumber)
    {
        int count = (spindle.Port is string ports) ? Math.Min(ports.Split(IoPorts.PortSeparator).Length, MaxPorts) : 0;
        return new SpindlePorts(
            count > 0 ? PortNumberFor(spindleNumber, 0) : -1,
            count > 1 ? PortNumberFor(spindleNumber, 1) : -1,
            count > 2 ? PortNumberFor(spindleNumber, 2) : -1);
    }

    /// <summary>
    /// The general-purpose output one of a spindle's three ports occupies
    /// </summary>
    /// <remarks>
    /// Numbered down from the top of the range, so that creating a spindle does not consume output
    /// numbers M42 might be using
    /// </remarks>
    public static int PortNumberFor(int spindleNumber, int index)
        => Ports.GpioManager.MaxGpOutPorts - 1 - ((spindleNumber * MaxPorts) + index);

    /// <summary>
    /// Find a spindle by number
    /// </summary>
    /// <remarks>The caller must hold the object model lock</remarks>
    public Spindle? Find(int spindleNumber)
        => model.Spindles.GetAt(spindleNumber);

    /// <summary>
    /// Find a spindle, or give its number a spindle with RepRapFirmware's defaults that is not configured yet
    /// </summary>
    /// <param name="spindleNumber">The spindle</param>
    /// <returns>The spindle</returns>
    /// <remarks>RepRapFirmware's <c>Spindle</c> constructor. The caller must hold the object model write lock</remarks>
    public Spindle GetOrCreate(int spindleNumber)
        => model.Spindles.GetOrAddAt(spindleNumber, () => new Spindle
        {
            Active = 0,
            CanReverse = false,
            Current = 0,
            Frequency = 0,
            IdlePwm = DefaultIdlePwm,
            Max = DefaultMaxRpm,
            MaxPwm = DefaultMaxPwm,
            Min = DefaultMinRpm,
            MinPwm = DefaultMinPwm,
            State = SpindleState.Unconfigured,
            Type = SpindleType.EnaDir
        });

    /// <inheritdoc/>
    /// <remarks>A spindle's ports are released before they are reassigned (<c>IoPort::AssignPorts</c>)</remarks>
    public PortRelease Release => PortRelease.BeforeReassigning;

    /// <inheritdoc/>
    public string? PortOf(Spindle spindle) => spindle.Port;

    /// <summary>
    /// Take a spindle's ports and the outputs they were created as out of the object model, keeping the spindle
    /// </summary>
    /// <param name="spindleNumber">The spindle</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public void Remove(int spindleNumber)
    {
        if (Find(spindleNumber) is Spindle spindle)
        {
            spindle.Port = null;
            spindle.CanReverse = false;
        }
        for (int index = 0; index < MaxPorts; index++)
        {
            gpioManager.Remove(PortNumberFor(spindleNumber, index));
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One output per port, up to three, each on the board the first port named. An address in front of
    /// a later port is taken off: the handler has refused one that names another board
    /// </remarks>
    public IReadOnlyList<PortClaim> ClaimsFor(int spindleNumber, byte board, string localPort)
        => [.. localPort.Split(IoPorts.PortSeparator).Take(MaxPorts).Select((port, index) =>
        {
            IoPorts.RemoveBoardAddress(port, out string local);
            return new PortClaim(board, PortNumberFor(spindleNumber, index), local);
        })];

    /// <inheritdoc/>
    public ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
        => gpioManager.SendReleaseAsync(claim, cancellationToken);

    /// <summary>
    /// Record the outputs a spindle's ports were created as
    /// </summary>
    /// <param name="spindleNumber">The spindle</param>
    /// <param name="port">Reduced port names, as M950 R gave them</param>
    /// <param name="claims">The ports as they were claimed</param>
    /// <param name="pwmFrequency">Frequency of the PWM output</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public void RecordPorts(int spindleNumber, string port, IReadOnlyList<PortClaim> claims, int pwmFrequency)
    {
        Spindle spindle = GetOrCreate(spindleNumber);
        spindle.Port = port;
        spindle.CanReverse = claims.Count >= MaxPorts;
        for (int index = 0; index < claims.Count; index++)
        {
            GpOutputPort output = gpioManager.Create(claims[index].Number);
            output.Port = IoPorts.AddBoardAddress(claims[index].Board, claims[index].Port);
            output.Freq = (index == 0) ? pwmFrequency : GpOutputPort.DefaultFrequency;
        }
    }

    /// <summary>
    /// Start a spindle in a direction, or stop it, at the RPM it is configured to turn at
    /// </summary>
    /// <param name="spindleNumber">The spindle, which need not be configured</param>
    /// <param name="state">Forward, reverse or stopped</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Spindle::SetState</c>, which sets the state of any spindle in its table and
    /// writes whatever ports it has. The caller must not hold the object model lock
    /// </remarks>
    public async ValueTask<Message> SetStateAsync(int spindleNumber, SpindleState state, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            GetOrCreate(spindleNumber).State = state;
        }
        return await DriveAsync(spindleNumber, rpm: null, cancellationToken);
    }

    /// <summary>
    /// Stop a spindle, keeping the speed it was configured to turn at
    /// </summary>
    /// <remarks>RepRapFirmware's <c>Spindle::SetState(SpindleState::stopped)</c>. A spindle that does not exist is left alone</remarks>
    public async ValueTask<Message> StopAsync(int spindleNumber, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (Find(spindleNumber) is null)
            {
                return new Message();
            }
        }
        return await SetStateAsync(spindleNumber, SpindleState.Stopped, cancellationToken);
    }

    /// <summary>
    /// Whether a spindle can turn at a speed
    /// </summary>
    /// <remarks>RepRapFirmware's <c>Spindle::IsValidRpm</c>. The caller must hold the object model lock</remarks>
    public static bool IsValidRpm(Spindle spindle, int rpm) => rpm >= (spindle.Min ?? 0) && rpm <= (spindle.Max ?? 0);

    /// <summary>
    /// Set the speed a spindle turns at when it is started, and optionally apply it to its outputs at once
    /// </summary>
    /// <param name="spindleNumber">The spindle</param>
    /// <param name="rpm">The speed</param>
    /// <param name="updateCurrentRpm">Whether the spindle's outputs are written for the speed now</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Spindle::SetConfiguredRpm</c>, whose <c>Spindle::SetRpm</c> writes a stopped spindle's outputs
    /// back to the stopped state. The caller must not hold the object model lock
    /// </remarks>
    public async ValueTask<Message> SetConfiguredRpmAsync(int spindleNumber, int rpm, bool updateCurrentRpm,
                                                          CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            GetOrCreate(spindleNumber).Active = rpm;
        }
        return updateCurrentRpm ? await DriveAsync(spindleNumber, rpm, cancellationToken) : new Message();
    }

    /// <summary>
    /// Stop every configured spindle
    /// </summary>
    /// <remarks>
    /// What a bare M5 does, and what stopping a job has to do. Every spindle is told whether or not
    /// an earlier one refused, as RepRapFirmware's loop over the spindles does (GCodes2.cpp case 5):
    /// a spindle left turning because the one before it would not stop is the worse outcome. A
    /// refusal is logged rather than returned, because a job that is stopping has nobody left to
    /// report it to, and a spindle that would not stop is exactly what somebody wants to find in the
    /// log afterwards
    /// </remarks>
    public async ValueTask StopAllAsync(CancellationToken cancellationToken)
    {
        List<int> spindles = [];
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            for (int spindleNumber = 0; spindleNumber < model.Spindles.Count; spindleNumber++)
            {
                if (model.Spindles[spindleNumber] is { State: not SpindleState.Unconfigured })
                {
                    spindles.Add(spindleNumber);
                }
            }
        }

        foreach (int spindleNumber in spindles)
        {
            Message reply = await StopAsync(spindleNumber, cancellationToken);
            if (!reply.Succeeded())
            {
                logger.LogWarning("Could not stop spindle {Spindle}: {Error}", spindleNumber, reply.Content);
            }
        }
    }

    /// <summary>
    /// Write a spindle's outputs for its state and a speed
    /// </summary>
    /// <param name="spindleNumber">The spindle</param>
    /// <param name="rpm">Speed to turn at, or null for the configured speed</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Spindle::SetRpm</c>: a running spindle's speed is limited to its range, the
    /// direction is set before the speed so that a turning spindle is never reversed under power, and a
    /// fwdRev spindle drives its forward output only forwards. A port that is refused stops the rest
    /// </remarks>
    private async ValueTask<Message> DriveAsync(int spindleNumber, int? rpm, CancellationToken cancellationToken)
    {
        SpindlePorts ports;
        bool running, reverse, onOff;
        float pwm;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(spindleNumber) is not Spindle spindle)
            {
                return new Message();
            }

            ports = PortsFor(spindle, spindleNumber);
            int speed = rpm ?? spindle.Active ?? 0;
            running = spindle.State is SpindleState.Forward or SpindleState.Reverse && speed != 0;
            reverse = running && spindle.State == SpindleState.Reverse;
            onOff = running && !(reverse && spindle.Type == SpindleType.FwdRev);
            if (running)
            {
                speed = Math.Clamp(speed, spindle.Min ?? 0, Math.Max(spindle.Min ?? 0, spindle.Max ?? 0));
                pwm = PwmForRpm(spindle, speed);
                spindle.Current = speed;
            }
            else
            {
                pwm = spindle.IdlePwm ?? DefaultIdlePwm;
                spindle.Current = 0;
            }
        }

        // Stopping turns the spindle off before anything else, starting turns it on last
        List<(int Port, float Value)> writes = running
            ? [(ports.Reverse, reverse ? 1.0f : 0.0f), (ports.Pwm, pwm), (ports.OnOff, onOff ? 1.0f : 0.0f)]
            : [(ports.OnOff, 0.0f), (ports.Reverse, 0.0f), (ports.Pwm, pwm)];
        List<Message> replies = [];
        foreach ((int port, float value) in writes)
        {
            if (port < 0)
            {
                continue;
            }
            Message reply = await gpioManager.WriteAsync(port, value, isServo: false, cancellationToken);
            if (!reply.Succeeded())
            {
                // TODO: the model keeps the state and speed asked for although the outputs were not all
                // written; what it should hold instead is QUESTIONS.md question 5
                return reply;
            }
            replies.Add(reply);
        }
        return replies.ToMessage();
    }

    /// <summary>
    /// The duty cycle that turns a spindle at a speed within its range
    /// </summary>
    /// <remarks>RepRapFirmware's <c>Spindle::SetRpm</c>, a linear map from the RPM range onto the PWM range</remarks>
    private static float PwmForRpm(Spindle spindle, int rpm)
    {
        int min = spindle.Min ?? 0;
        int max = spindle.Max ?? 0;
        float minPwm = spindle.MinPwm ?? DefaultMinPwm;
        float maxPwm = spindle.MaxPwm ?? DefaultMaxPwm;
        if (max <= min)
        {
            return maxPwm;                      // no usable range configured, so run at full
        }
        return ((float)(rpm - min) / (max - min) * (maxPwm - minPwm)) + minPwm;
    }
}
