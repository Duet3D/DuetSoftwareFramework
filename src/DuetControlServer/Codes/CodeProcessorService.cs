
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace DuetControlServer.Codes;

/// <summary>
/// Service implementation of the code processor
/// </summary>
/// <param name="codeProcessor">Code processor</param>
public class CodeProcessorService(CodeProcessor codeProcessor) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        stoppingToken.Register(codeProcessor.StopPipelines);
        try
        {
            await Task.WhenAll(codeProcessor.Processors.Value.Select(processor => processor.ExecuteAsync()));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // expected on shutdown
        }
    }
}
