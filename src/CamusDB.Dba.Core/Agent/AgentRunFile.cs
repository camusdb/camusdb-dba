/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using System.Text.Json;
using CamusDB.Dba.Core.Client;
using CamusDB.Dba.Core.Config;
using CamusDB.Dba.Core.Safety;

namespace CamusDB.Dba.Core.Agent;

/// <summary>
/// What the collector hands to the MCP server of one headless agent run, in a file that only the
/// owner can read, in a directory that only the owner can open. <see cref="Variable"/> names the
/// file. The coding agent passes that variable to the MCP server it starts; for Codex, the
/// configuration sets it explicitly with the <c>{run_file}</c> placeholder.
///
/// <para><b>Why a file and not the environment.</b> The coding agent and every process it starts
/// would inherit a password in the environment. The file holds the credentials of the one cluster
/// the run diagnoses, and the collector deletes it when the run ends.</para>
///
/// <para><b>What it tells the MCP server.</b> That it serves a headless run (so the operator-only
/// actions are refused), the id of the run (so every recommendation and status change records it),
/// and which configuration file the collector read.</para>
/// </summary>
public sealed record AgentRunFile(string? Config, long AgentRunId, string Cluster, NodeCredentials Credentials)
{
    /// <summary>The environment variable that holds the path of the file.</summary>
    public const string Variable = "CAMUS_DBA_RUN_FILE";

    public static AgentRunFile Read(string path) =>
        JsonSerializer.Deserialize<AgentRunFile>(File.ReadAllText(path), DbaConfig.JsonOptions)
            ?? throw new InvalidDataException($"The run file '{path}' is empty.");

    /// <summary>The run file that <see cref="Variable"/> names, or null in an interactive session.</summary>
    public static AgentRunFile? FromEnvironment() =>
        Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } path ? Read(path) : null;

    /// <summary>
    /// The credentials of <see cref="Cluster"/> for the MCP server's node clients. Any other cluster
    /// reads the environment, which in an agent run has no credential.
    /// </summary>
    public NodeCredentialSource CredentialSource() =>
        (cluster, _) => ValueTask.FromResult<NodeCredentials?>(cluster.Name == Cluster ? Credentials : null);

    /// <summary>Hides the credentials, so that a log of the record shows none.</summary>
    public override string ToString() => $"AgentRunFile {{ Config = {Config}, AgentRunId = {AgentRunId}, Cluster = {Cluster} }}";

    /// <summary>Writes the file readable and writable by the owner only.</summary>
    public void Write(string path) => PrivateFiles.Write(path, JsonSerializer.Serialize(this, DbaConfig.JsonOptions));
}
