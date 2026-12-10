/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Detection;
using CamusDB.Dba.Core.History;
using CamusDB.Dba.Core.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace CamusDB.Dba.Mcp;

/// <summary>Registers <see cref="DbaTools"/> and what it needs on an MCP server.</summary>
public static class DbaToolsRegistration
{
    /// <summary>
    /// Adds the tools. The descriptions are attributes, so they are constants. The one that depends on
    /// the configuration is replaced here: a description that offers a <c>SELECT</c> which the server then
    /// refuses costs the agent a turn each time.
    /// </summary>
    /// <param name="server">The server that gets the tools.</param>
    /// <param name="config">The configuration of the agent.</param>
    /// <param name="openBackends">Opens the stores. The service provider disposes the result.</param>
    /// <param name="clients">Builds the node clients.</param>
    /// <param name="actor">Who calls the tools: <see cref="Actor.AgentRun"/> for a headless run that the
    /// collector started, <see cref="Actor.InteractiveSession"/> (the default) when a person runs the agent.</param>
    public static IMcpServerBuilder WithDbaTools(this IMcpServerBuilder server, DbaConfig config, Func<DbaBackends> openBackends, INodeClientFactory clients, Actor? actor = null)
    {
        server.Services.AddSingleton(_ => openBackends());
        server.Services.AddSingleton(s => new DbaToolService(config, s.GetRequiredService<DbaBackends>(), clients, actor: actor));
        server.WithTools<DbaTools>();

        server.Services.PostConfigure<McpServerOptions>(options =>
        {
            if (options.ToolCollection is { } tools && tools.TryGetPrimitive("run_diagnostic_query", out McpServerTool? tool))
                tool.ProtocolTool.Description = DbaToolService.DescribeDiagnosticQuery(config);
        });

        return server;
    }
}
