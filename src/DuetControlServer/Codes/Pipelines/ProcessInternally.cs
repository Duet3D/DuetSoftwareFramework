using DuetAPI.Commands;
using DuetAPI.Connection;
using DuetControlServer.Link;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Pipelines;

/// <summary>
/// Code stage where codes are processed internally (if possible)
/// </summary>
/// <param name="channelProcessor">Channel processor</param>
/// <param name="codeProcessor">Code processor</param>
/// <param name="linkInterface">Link interface</param>
/// <param name="lifetime">Application lifetime</param>
/// <param name="settings">Application settings</param>
public sealed class ProcessInternally(ChannelProcessor channelProcessor, CodeProcessor codeProcessor, LinkInterface linkInterface, IOptions<Settings> settings, IHostApplicationLifetime lifetime)
    : PipelineBase(PipelineStage.ProcessInternally, channelProcessor, codeProcessor, lifetime, settings)
{
    /// <inheritdoc />
    public override async ValueTask ProcessCodeAsync(PipelineStackItem stackItem, Commands.Code code)
    {
        if (!code.Flags.HasFlag(CodeFlags.IsInternallyProcessed))
        {
            try
            {
                bool resolved = await code.ProcessInternally();
                code.Flags |= CodeFlags.IsInternallyProcessed;
                await ChannelProcessor.WriteCodeAsync(code, resolved ? PipelineStage.Executed : PipelineStage.Post);
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException)
                {
                    ChannelProcessor.Logger.LogError(e, "Failed to execute code {Code} on internal processing stage", code);

                    // A failed meta command or move in a file ends that file and everything that called it, like abort does and like RRF does
                    // in standalone mode. Other failed codes only report their error. This has to happen before the next code is processed,
                    // because the codes after this one have been read already
                    if (code.File is not null && (code.Type == CodeType.Keyword || (code.Type == CodeType.GCode && code.MajorNumber is >= 0 and <= 3)))
                    {
                        try
                        {
                            await linkInterface.AbortAllAsync(code.Channel, code.CancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            // the file has been aborted already, its reader still sees the error of this code
                        }
                    }
                }
                CodeProcessor.CancelCode(code, e);
            }
        }
        else
        {
            IPC.Processors.CodeInterception.GetCodeBeingIntercepted(code.Connection, out InterceptionMode mode);
            await ChannelProcessor.WriteCodeAsync(code, (mode != InterceptionMode.Post) ? PipelineStage.Post : PipelineStage.Firmware);
        }
    }
}
