/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

using Microsoft.Extensions.Logging;

namespace CamusDB.Dba.Mcp;

/// <summary>
/// Writes each log event of the MCP server to stderr as one line: the level, the category, the
/// message, and the exception type. It writes no stack trace. The coding agent keeps the server's
/// stderr in its own logs, and a stack trace there shows paths and internals that nobody reading
/// those logs needs. stdout is not used: it carries the MCP protocol.
/// </summary>
internal sealed class StderrLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new StderrLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class StderrLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            string message = formatter(state, exception).ReplaceLineEndings(" ");
            string type = exception is null ? "" : $" ({exception.GetType().Name})";

            Console.Error.WriteLine($"{logLevel.ToString().ToLowerInvariant()}: {category}: {message}{type}");
        }
    }
}
