using DuetAPI.ObjectModel;
using Microsoft.Extensions.DependencyInjection;
using DuetControlServer.Utility;

namespace DuetControlServer.Motion;

/// <summary>
/// Extensions for the service collection
/// </summary>
public static partial class ServiceCollectionExtensions
{
    /// <summary>
    /// Add motion functionality to the service collection
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <returns>Service collection</returns>
    public static IServiceCollection AddMotion(this IServiceCollection services)
    {
        // Determine which communication method to use
        var serviceProvider = services.BuildServiceProvider();
        var settings = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Settings>>().Value;

        return services
            // Shared between the link dispatcher, which records what the engine reports, and the
            // motion service, which acts on it
            .AddSingleton<MotionTracker>()
            // Where G-codes become queued moves. Shared with the code handlers, which is the whole
            // point of it: every move has to be built in the order it was commanded
            .AddSingleton<MovePlanner>()
            // Which channel may command motion, taken by moves and by codes that wait for standstill
            .AddSingleton<MovementLock>()
            // Reported in M122: when a homing move ends somewhere unexpected, this is the only place
            // that says how far along the chain from the switch to the machine position it got
            .AddSingleton<EndstopCorrection>()
            .AddSingleton<IDiagnostics, EndstopCorrection>(services => services.GetRequiredService<EndstopCorrection>())
            .AddSingleton<MotionDiagnostics>()
            .AddSingleton<IDiagnostics, MotionDiagnostics>(services => services.GetRequiredService<MotionDiagnostics>())
            // The height map in effect. Shared between the codes that load it and the move builder
            // that applies it, which is why it is not simply a field of either
            .AddSingleton<BedCompensation>()
            // The bed probe points G30 P records, kept between codes until G32 or G30 S uses them
            .AddSingleton<ProbePointSet>()
            // Whether Z's datum came from a probe, set and cleared by the codes that home, unhome and name Z
            .AddSingleton<HomingState>()
            // Turns a movement code into the move the engine is asked to run. Given the planner's
            // builder and interpreter position rather than the planner, because building a move
            // reads where the last one left the machine and nothing else the planner does
            .AddSingleton(services => new MoveInterpreter(
                services.GetRequiredService<Model.ObjectModel>(),
                services.GetRequiredService<MovePlanner>().Builder,
                services.GetRequiredService<MovePlanner>().State,
                services.GetRequiredService<BedCompensation>(),
                services.GetRequiredService<EndstopCorrection>(),
                () => services.GetRequiredService<Tools.ToolManager>().Current,
                services.GetRequiredService<Link.Expansion.ExpansionBoardManager>().GetClosedEndstopSwitches,
                services.GetRequiredService<Heat.ColdExtrusionInterlock>().ExtruderMovementAllowed,
                services.GetRequiredService<DebugFlags>(),
                services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MoveInterpreter>>()))
            .AddHostedService<MotionService>();
    }
}
