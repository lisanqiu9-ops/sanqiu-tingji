using System.Text;
using SanqiuTingji;

// Zero-daemon local MCP server (stdio / JSON-RPC 2.0) for SanqiuTingji.
// Usage: sanqiu-mcp [--data <data-root-folder>]
Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

string? explicitDir = null;
var dataAt = Array.IndexOf(args, "--data");
if (dataAt >= 0 && dataAt + 1 < args.Length)
    explicitDir = args[dataAt + 1];
else if (Environment.GetEnvironmentVariable("SANQIU_DATA_DIR") is { Length: > 0 } envDir)
    explicitDir = envDir;

if (string.IsNullOrWhiteSpace(explicitDir))
    DataRoot.ApplyConfiguredPaths();
else
    Paths.ApplyDataRoot(explicitDir);

var server = new McpServer(Paths.Roaming);
server.Run(Console.In, Console.Out);
