using CounterStrikeSharp.API.Core;
using FiveStack.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace FiveStack;

public class FiveStackServiceCollection : IPluginServiceCollection<FiveStackPlugin>
{
    public void ConfigureServices(IServiceCollection serviceCollection)
    {
        serviceCollection.AddSingleton<MatchService>();

        serviceCollection.AddSingleton<RoundRestoreState>();
        serviceCollection.AddSingleton<MatchEvents>();
        serviceCollection.AddSingleton<GameServer>();
        serviceCollection.AddSingleton<GameDemos>();
        serviceCollection.AddSingleton<GameBackUpRounds>();
        serviceCollection.AddSingleton<SurrenderSystem>();
        serviceCollection.AddSingleton<EnvironmentService>();
        serviceCollection.AddSingleton<SteamAPI>();
        serviceCollection.AddSingleton<INetworkServerService>();

        serviceCollection.AddSingleton<CoachSystem>();
        serviceCollection.AddSingleton<CaptainSystem>();
        serviceCollection.AddSingleton<RankSystem>();
        serviceCollection.AddSingleton<IdleMapReload>();
        // Singleton: the offline set has to outlive the transient MatchManager
        // that gets rebuilt on every match refresh.
        serviceCollection.AddSingleton<CameraSystem>();
        serviceCollection.AddSingleton<RadarFeed>();

        serviceCollection.AddTransient<MatchManager>();
        serviceCollection.AddTransient<VoteSystem>();
        serviceCollection.AddTransient<KnifeSystem>();
        serviceCollection.AddTransient<ReadySystem>();
        serviceCollection.AddTransient<TimeoutSystem>();
    }
}
