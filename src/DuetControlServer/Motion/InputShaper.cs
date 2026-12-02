using System;
using DuetAPI.ObjectModel;
using DuetControlServer.Motion.Native;

namespace DuetControlServer.Motion;

/// <summary>
/// The impulses of an input shaper: what M593 works out from the shaper type, frequency and damping,
/// and what the expansion boards shape every move with
/// </summary>
/// <remarks>
/// RepRapFirmware's AxisShaper::Configure. The arithmetic is single precision, as the firmware's is,
/// because the coefficients and the delays in step clocks are what go on the bus
/// </remarks>
internal static class InputShaper
{
    /// <summary>Lowest frequency M593 F accepts, in Hz (AxisShaper.h)</summary>
    public const float MinFrequency = 4.0f;

    /// <summary>Highest frequency M593 F accepts, in Hz (AxisShaper.h)</summary>
    public const float MaxFrequency = 400.0f;

    /// <summary>Most impulses a shaper may have, which a custom shaper's H gives all but the last of</summary>
    public const int MaxImpulses = 5;

    /// <summary>
    /// Highest damping a shaper of a type takes: the EI shapers' coefficients are fitted only up to
    /// 0.3 and 0.2
    /// </summary>
    /// <param name="type">Shaper type</param>
    /// <returns>The limit of M593 S</returns>
    public static float MaxDamping(InputShapingType type) => type switch
    {
        InputShapingType.EI2 => 0.3f,
        InputShapingType.EI3 => 0.2f,
        _ => 0.9f
    };

    /// <summary>
    /// Work out the impulses of a shaper
    /// </summary>
    /// <param name="type">Shaper type</param>
    /// <param name="frequency">Frequency of the ringing to cancel, in Hz</param>
    /// <param name="damping">Damping ratio of the ringing</param>
    /// <param name="customAmplitudes">For a custom shaper, the amplitudes of all but the last impulse</param>
    /// <param name="customDelays">For a custom shaper, the delays of all but the first impulse in step
    /// clocks, or null to space them half a damped period apart</param>
    /// <returns>The amplitude of each impulse, which add up to 1, its delay in step clocks, and the damping
    /// the shaper took, which is no more than <see cref="MaxDamping"/></returns>
    /// <remarks>
    /// As RepRapFirmware does, the damped period comes from the damping as given and the coefficients from
    /// the damping limited to what the shaper takes
    /// </remarks>
    public static (float[] Amplitudes, uint[] Delays, float Damping) Impulses(InputShapingType type, float frequency, float damping,
                                                               float[]? customAmplitudes = null, uint[]? customDelays = null)
    {
        float sqrtOneMinusZetaSquared = MathF.Sqrt(1.0f - damping * damping);
        float dampedFrequency = frequency * sqrtOneMinusZetaSquared;
        uint dampedPeriod = (uint)MathF.Round(MotionLimits.StepClockRate / dampedFrequency, MidpointRounding.ToEven);
        float k = MathF.Exp(-damping * MathF.PI / sqrtOneMinusZetaSquared);
        float zeta = MathF.Min(damping, MaxDamping(type));
        float zetaSquared = zeta * zeta, zetaCubed = zetaSquared * zeta;

        float[] amplitudes;
        uint[] delays;
        switch (type)
        {
            case InputShapingType.Custom:
            {
                float[] given = customAmplitudes ?? throw new ArgumentNullException(nameof(customAmplitudes));
                amplitudes = new float[given.Length + 1];
                given.CopyTo(amplitudes, 0);
                delays = new uint[given.Length + 1];
                for (int i = 1; i <= given.Length; i++)
                {
                    delays[i] = customDelays is not null ? customDelays[i - 1] : (dampedPeriod * (uint)i) / 2;
                }
                break;
            }

            case InputShapingType.MZV:
            {
                // RepRapFirmware takes these from Klipper
                float kMzv = MathF.Exp(-damping * 0.75f * MathF.PI / sqrtOneMinusZetaSquared);
                float a1 = 1.0f - 0.5f * MathF.Sqrt(2.0f);
                float a2 = (MathF.Sqrt(2.0f) - 1.0f) * kMzv;
                float a3 = a1 * kMzv * kMzv;
                float sum = a1 + a2 + a3;
                amplitudes = [a1 / sum, a2 / sum, 0.0f];
                delays = [0, (3 * dampedPeriod) / 8, 0];
                delays[2] = 2 * delays[1];
                break;
            }

            case InputShapingType.ZVD:
            {
                float j = (1.0f + k) * (1.0f + k);
                amplitudes = [1.0f / j, 2.0f * k / j, 0.0f];
                delays = [0, dampedPeriod / 2, dampedPeriod];
                break;
            }

            case InputShapingType.ZVDD:
            {
                float j = (1.0f + k) * (1.0f + k) * (1.0f + k);
                amplitudes = [1.0f / j, 3.0f * k / j, 3.0f * k * k / j, 0.0f];
                delays = [0, dampedPeriod / 2, dampedPeriod, (3 * dampedPeriod) / 2];
                break;
            }

            case InputShapingType.ZVDDD:
            {
                float square = (1.0f + k) * (1.0f + k);
                float j = square * square;
                amplitudes = [1.0f / j, 4.0f * k / j, 6.0f * k * k / j, 4.0f * k * k * k / j, 0.0f];
                delays = [0, dampedPeriod / 2, dampedPeriod, (3 * dampedPeriod) / 2, 2 * dampedPeriod];
                break;
            }

            case InputShapingType.EI2:
                amplitudes =
                [
                    0.16054f + 0.76699f * zeta + 2.26560f * zetaSquared - 1.22750f * zetaCubed,
                    0.33911f + 0.45081f * zeta - 2.58080f * zetaSquared + 1.73650f * zetaCubed,
                    0.34089f - 0.61533f * zeta - 0.68765f * zetaSquared + 0.42261f * zetaCubed,
                    0.0f
                ];
                delays =
                [
                    0,
                    Clocks(0.49890f + 0.16270f * zeta - 0.54262f * zetaSquared + 6.16180f * zetaCubed, dampedPeriod),
                    Clocks(0.99748f + 0.18382f * zeta - 1.58270f * zetaSquared + 8.17120f * zetaCubed, dampedPeriod),
                    Clocks(1.49920f - 0.09297f * zeta - 0.28338f * zetaSquared + 1.85710f * zetaCubed, dampedPeriod)
                ];
                break;

            case InputShapingType.EI3:
                amplitudes =
                [
                    0.11275f + 0.76632f * zeta + 3.29160f * zetaSquared - 1.44380f * zetaCubed,
                    0.23698f + 0.61164f * zeta - 2.57850f * zetaSquared + 4.85220f * zetaCubed,
                    0.30008f - 0.19062f * zeta - 2.14560f * zetaSquared + 0.13744f * zetaCubed,
                    0.23775f - 0.73297f * zeta + 0.46885f * zetaSquared - 2.08650f * zetaCubed,
                    0.0f
                ];
                delays =
                [
                    0,
                    Clocks(0.49974f + 0.23834f * zeta + 0.44559f * zetaSquared + 12.4720f * zetaCubed, dampedPeriod),
                    Clocks(0.99849f + 0.29808f * zeta - 2.36460f * zetaSquared + 23.3990f * zetaCubed, dampedPeriod),
                    Clocks(1.49870f + 0.10306f * zeta - 2.01390f * zetaSquared + 17.0320f * zetaCubed, dampedPeriod),
                    Clocks(1.99960f - 0.28231f * zeta + 0.61536f * zetaSquared + 5.40450f * zetaCubed, dampedPeriod)
                ];
                break;

            default:
                amplitudes = [0.0f];
                delays = [0];
                break;
        }

        // The last impulse makes the amplitudes add up to 1
        float total = 0.0f;
        for (int i = 0; i + 1 < amplitudes.Length; i++)
        {
            total += amplitudes[i];
        }
        amplitudes[^1] = 1.0f - total;
        return (amplitudes, delays, zeta);

        static uint Clocks(float periods, uint dampedPeriod) => (uint)MathF.Round(periods * dampedPeriod, MidpointRounding.ToEven);
    }
}
