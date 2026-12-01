using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetControlServer.Link.Protocol.Shared;

namespace DuetControlServer.Link.Protocol.CanMessages;

/// <summary>
/// Per-driver settings addressed to whichever expansion boards carry the drivers
/// </summary>
/// <remarks>
/// <para>
/// The <c>CanMessageMultipleDrivesRequest</c> family carries one value per driver, but a message goes
/// to a single board and its <c>DriversToUpdate</c> bitmap is in that board's local driver numbers. A
/// setting applied to a set of <see cref="DriverId"/>s therefore has to be split by board address
/// first, which is what this does.
/// </para>
/// <para>
/// Values are packed in ascending order of local driver number rather than at the driver's own index:
/// the receiving board walks the bitmap and takes the next value for each bit it finds, so the n'th
/// value belongs to the n'th set bit. Only those values are transmitted, the message working its own
/// length out from the bitmap, so the bitmap has to be set before the message is sent.
/// </para>
/// </remarks>
internal static class RemoteDrivers
{
    /// <summary>
    /// Highest local driver number the 16-bit bitmap can address
    /// </summary>
    private const int MaxLocalDriver = 15;

    /// <summary>
    /// How many drivers one message can carry, which is the length of its value array
    /// </summary>
    private const int MaxDriversPerMessage = 8;

    /// <summary>
    /// A driver and the value being applied to it
    /// </summary>
    /// <typeparam name="T">Type of the value</typeparam>
    /// <param name="Driver">The driver</param>
    /// <param name="Value">Value to apply to it</param>
    internal readonly record struct DriverValue<T>(DriverId Driver, T Value);

    /// <summary>
    /// What one board made of a request for some of its drivers
    /// </summary>
    /// <param name="Board">CAN address of the board</param>
    /// <param name="Drivers">The drivers the request was for</param>
    /// <param name="Reply">What the board said</param>
    internal readonly record struct BoardReply(byte Board, IReadOnlyList<DriverId> Drivers, Message Reply)
    {
        /// <summary>
        /// Whether the board took the request for a driver
        /// </summary>
        /// <param name="driver">The driver</param>
        /// <returns>True if the request was for the driver and the board applied it</returns>
        /// <remarks>
        /// A board works through the drivers of a request one at a time, naming each one it cannot do
        /// ("No such driver 1.5", "Driver 1.0 does not support x7 microstepping") and applying the
        /// rest. A refusal that names none of them - a request it could not read, or a board that never
        /// answered - applied to none
        /// </remarks>
        public bool Accepted(DriverId driver)
        {
            if (!Drivers.Contains(driver))
            {
                return false;
            }
            if (Reply.Succeeded())
            {
                return true;
            }
            string text = Reply.Content;
            return Drivers.Any(named => Names(text, named)) && !Names(text, driver);
        }

        /// <summary>Whether a board's reply names a driver, as <c>board.driver</c></summary>
        private static bool Names(string text, DriverId driver)
            => Regex.IsMatch(text, $@"(?<![\d.]){driver.Board}\.{driver.Port}(?!\d)");
    }

    /// <summary>
    /// What the boards made of a request for a set of drivers, one reply per message sent
    /// </summary>
    /// <param name="Boards">Each board's reply and the drivers it was for</param>
    internal sealed record DriverReplies(IReadOnlyList<BoardReply> Boards)
    {
        /// <summary>
        /// Whether the board carrying a driver took the request for it
        /// </summary>
        /// <param name="driver">The driver</param>
        /// <returns>True if the driver's board applied it</returns>
        public bool Accepted(DriverId driver) => Boards.Any(board => board.Accepted(driver));

        /// <summary>
        /// What the boards said, collected into the one message a code returns
        /// </summary>
        /// <returns>The replies, reported as the worst of them</returns>
        public Message ToMessage() => Boards.Select(board => board.Reply).ToMessage();
    }

    /// <summary>
    /// Send one request to each board for the drivers of a set that it carries
    /// </summary>
    /// <param name="drivers">The drivers</param>
    /// <param name="send">Sends the request to one board, given its address and the bitmap of its own driver numbers</param>
    /// <returns>What each board made of it</returns>
    /// <remarks>
    /// For the requests that carry a bitmap of drivers and no value per driver, so a board takes all
    /// of its drivers in one request (RRF CanDriversList). Every board is asked whatever an earlier
    /// one said
    /// </remarks>
    public static async ValueTask<DriverReplies> SendPerBoardAsync(IEnumerable<DriverId> drivers,
                                                                  Func<byte, ushort, Task<Message>> send)
    {
        List<BoardReply> replies = [];
        foreach (IGrouping<int, DriverId> board in drivers.Distinct().GroupBy(driver => driver.Board).OrderBy(board => board.Key))
        {
            CheckAddress(board.Key);
            ushort bitmap = 0;
            foreach (DriverId driver in board)
            {
                bitmap |= Bit(driver);
            }
            replies.Add(new BoardReply((byte)board.Key, DriversOf((byte)board.Key, bitmap), await send((byte)board.Key, bitmap)));
        }
        return new DriverReplies(replies);
    }

    /// <summary>
    /// Tell the boards the steps per mm and microstepping of their drivers (M92, M350, M584)
    /// </summary>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="values">Drivers with their steps per mm, microstepping and interpolation flag</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What each board made of it</returns>
    public static ValueTask<DriverReplies> SetStepsPerMmAndMicrosteppingAsync(
        LinkInterface linkInterface,
        IEnumerable<DriverValue<(float StepsPerMm, int Microstepping, bool Interpolated)>> values,
        CancellationToken cancellationToken = default)
        => SendAsync(values, async (board, bitmap, ordered) =>
        {
            CanMessageMultipleDrivesRequestStepsPerUnitAndMicrostepping message = new()
            {
                DriversToUpdate = bitmap
            };
            for (int i = 0; i < ordered.Length; i++)
            {
                // Bit 15 of the microstepping field is the interpolation flag; the board masks the
                // rest down to 10 bits when it reads it back out
                ushort microstepping = (ushort)((ordered[i].Microstepping & 0x03FF) | (ordered[i].Interpolated ? 0x8000 : 0));
                message.Values[i].Set(ordered[i].StepsPerMm, microstepping);
            }
            return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

    /// <summary>
    /// Set the motor current of a number of drivers (M906)
    /// </summary>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="values">Drivers and their currents in mA</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What each board made of it</returns>
    public static ValueTask<DriverReplies> SetMotorCurrentsAsync(LinkInterface linkInterface, IEnumerable<DriverValue<float>> values,
                                                                CancellationToken cancellationToken = default)
        => SendAsync(values, async (board, bitmap, ordered) =>
        {
            CanMessageMultipleDrivesRequestMotorCurrents message = new()
            {
                DriversToUpdate = bitmap
            };
            for (int i = 0; i < ordered.Length; i++)
            {
                message.Values[i] = ordered[i];
            }
            return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

    /// <summary>
    /// Enable, idle or disable a number of drivers (M17, M18, M84)
    /// </summary>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="values">Drivers and the state to put each in, with the idle current percentage</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What each board made of it</returns>
    public static ValueTask<DriverReplies> SetDriverStatesAsync(LinkInterface linkInterface,
                                                               IEnumerable<DriverValue<(ushort Mode, ushort IdlePercent)>> values,
                                                               CancellationToken cancellationToken = default)
        => SendAsync(values, async (board, bitmap, ordered) =>
        {
            CanMessageMultipleDrivesRequestDriverStateControl message = new()
            {
                DriversToUpdate = bitmap
            };
            for (int i = 0; i < ordered.Length; i++)
            {
                message.Values[i].Set(ordered[i].Mode, ordered[i].IdlePercent);
            }
            return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

    /// <summary>
    /// Set the standstill current percentage of a number of drivers (M917)
    /// </summary>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="values">Drivers and their standstill current percentages</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What each board made of it</returns>
    public static ValueTask<DriverReplies> SetStandstillCurrentFactorAsync(LinkInterface linkInterface,
                                                                          IEnumerable<DriverValue<float>> values,
                                                                          CancellationToken cancellationToken = default)
        => SendAsync(values, async (board, bitmap, ordered) =>
        {
            CanMessageMultipleDrivesRequestStandstillCurrentFactor message = new()
            {
                DriversToUpdate = bitmap
            };
            for (int i = 0; i < ordered.Length; i++)
            {
                message.Values[i] = ordered[i];
            }
            return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

    /// <summary>
    /// Set the pressure advance of a number of extruder drivers (M572)
    /// </summary>
    /// <param name="linkInterface">Link interface</param>
    /// <param name="values">Drivers and their pressure advance in seconds</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What each board made of it</returns>
    public static ValueTask<DriverReplies> SetPressureAdvanceAsync(LinkInterface linkInterface, IEnumerable<DriverValue<ShortPressureAdvanceParameters>> values,
                                                                  CancellationToken cancellationToken = default)
        => SendAsync(values, async (board, bitmap, ordered) =>
        {
            CanMessageMultipleDrivesRequestShortPressureAdvanceParameters message = new()
            {
                DriversToUpdate = bitmap
            };
            for (int i = 0; i < ordered.Length; i++)
            {
                message.Values[i] = ordered[i];
            }
            return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

    /// <summary>
    /// Send a per-driver setting to every board that carries one of the drivers
    /// </summary>
    /// <typeparam name="T">Type of the value</typeparam>
    /// <param name="values">Drivers and their values</param>
    /// <param name="send">Builds and sends one message, given the board, the bitmap and the values in bitmap order</param>
    /// <returns>What each board made of it</returns>
    private static async ValueTask<DriverReplies> SendAsync<T>(IEnumerable<DriverValue<T>> values, Func<byte, ushort, T[], Task<Message>> send)
    {
        List<BoardReply> replies = [];
        foreach ((byte board, ushort bitmap, T[] ordered) in GroupByBoard(values))
        {
            replies.Add(new BoardReply(board, DriversOf(board, bitmap), await send(board, bitmap, ordered)));
        }
        return new DriverReplies(replies);
    }

    /// <summary>The drivers a bitmap of a board's own driver numbers names, in ascending order</summary>
    private static DriverId[] DriversOf(byte board, ushort bitmap)
        => [.. Enumerable.Range(0, MaxLocalDriver + 1).Where(port => (bitmap & (1 << port)) != 0).Select(port => new DriverId(board, port))];

    /// <summary>The bit of a driver in its board's bitmap</summary>
    private static ushort Bit(DriverId driver)
        => (driver.Port is < 0 or > MaxLocalDriver)
            ? throw new ArgumentOutOfRangeException(nameof(driver), $"Driver {driver} is out of range")
            : (ushort)(1 << driver.Port);

    /// <summary>Check that a board address is one a request can go to</summary>
    private static void CheckAddress(int board)
    {
        if (board is < 0 or > CanId.MaxCanAddress)
        {
            throw new ArgumentOutOfRangeException(nameof(board), $"CAN address {board} is out of range");
        }
    }

    /// <summary>
    /// Group a set of per-driver values by the board that carries them
    /// </summary>
    /// <typeparam name="T">Type of the value</typeparam>
    /// <param name="values">Drivers and their values</param>
    /// <returns>One entry per board and message, with the bitmap of its local drivers and the values in bitmap order</returns>
    /// <exception cref="ArgumentOutOfRangeException">A driver number is outside what the bitmap can address</exception>
    /// <remarks>
    /// A board with more drivers than one message can carry is split across several, which is why
    /// this can yield more than one entry per board
    /// </remarks>
    public static IEnumerable<(byte Board, ushort DriverBitmap, T[] Values)> GroupByBoard<T>(IEnumerable<DriverValue<T>> values)
    {
        // Boards in ascending address order, as RepRapFirmware's CanDriversData keeps them
        foreach (IGrouping<int, DriverValue<T>> board in values.GroupBy(value => value.Driver.Board).OrderBy(board => board.Key))
        {
            CheckAddress(board.Key);

            // The receiver takes the n'th value for the n'th set bit, so ascending driver order is
            // what makes the bitmap and the values line up. Duplicates would set the same bit twice
            // and leave a value with no bit to belong to, so the last one given wins
            DriverValue<T>[] ordered = [.. board
                .GroupBy(value => value.Driver.Port)
                .Select(driver => driver.Last())
                .OrderBy(value => value.Driver.Port)];

            foreach (DriverValue<T>[] chunk in ordered.Chunk(MaxDriversPerMessage))
            {
                ushort bitmap = 0;
                foreach (DriverValue<T> value in chunk)
                {
                    bitmap |= Bit(value.Driver);
                }

                yield return ((byte)board.Key, bitmap, [.. chunk.Select(value => value.Value)]);
            }
        }
    }
}
