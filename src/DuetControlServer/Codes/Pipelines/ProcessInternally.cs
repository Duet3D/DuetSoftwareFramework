using DuetAPI.Commands;
using DuetAPI.Connection;
using System;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Pipelines
{
    /// <summary>
    /// Code stage where codes are processed internally (if possible)
    /// </summary>
    /// <remarks>
    /// Constructor of this class
    /// </remarks>
    /// <param name="processor">Chnanel processor</param>
    public class ProcessInternally(ChannelProcessor processor) : PipelineBase(PipelineStage.ProcessInternally, processor)
    {
        /// <summary>
        /// Try to process an incoming code
        /// </summary>
        /// <param name="stackItem">Stack item holding the code</param>
        /// <param name="code">Code to process</param>
        /// <returns>Asynchronous task</returns>
        public override async Task ProcessCodeAsync(PipelineStackItem stackItem, Commands.Code code)
        {
            if (!code.Flags.HasFlag(CodeFlags.IsInternallyProcessed))
            {
                try
                {
                    bool resolved = await code.ProcessInternally();
                    code.Flags |= CodeFlags.IsInternallyProcessed;
                    await Processor.WriteCodeAsync(code, resolved ? PipelineStage.Executed : PipelineStage.Post);
                }
                catch (Exception e)
                {
                    if (e is not OperationCanceledException)
                    {
                        Processor.Logger.Error(e, "Failed to execute code {0} on internal processing stage", code);

                        // A failed meta command or move in a file ends that file and everything that called it, like abort does and like RRF does
                        // in standalone mode. Other failed codes only report their error. This has to happen before the next code is processed,
                        // because the codes after this one have been read already.
                        if (!Settings.NoSpi && code.File is not null && (code.Type == CodeType.Keyword || (code.Type == CodeType.GCode && code.MajorNumber is >= 0 and <= 3)))
                        {
                            try
                            {
                                await SPI.Interface.AbortAllAsync(code.Channel);
                            }
                            catch (OperationCanceledException)
                            {
                                // DCS is shutting down
                            }
                        }
                    }
                    Codes.Processor.CancelCode(code, e);
                }
            }
            else
            {
                IPC.Processors.CodeInterception.GetCodeBeingIntercepted(code.Connection, out InterceptionMode mode);
                await Processor.WriteCodeAsync(code, (mode != InterceptionMode.Post) ? PipelineStage.Post : PipelineStage.Firmware);
            }
        }
    }
}
