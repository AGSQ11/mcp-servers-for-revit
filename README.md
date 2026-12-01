[![Cover Image](./assets/cover.png?v=2)](https://github.com/AGSQ11/mcp-servers-for-revit)

# mcp-servers-for-revit

**Connect AI assistants to Autodesk Revit via the Model Context Protocol.**

mcp-servers-for-revit enables AI clients like Claude, Cline, and other MCP-compatible tools to read, create, modify, and delete elements in Revit projects. It consists of three components: a TypeScript MCP server that exposes tools to AI, a C# Revit add-in that bridges commands into Revit, and a command set that implements the actual Revit API operations.

> [!NOTE]
> This is a fork of the original [revit-mcp](https://github.com/mcp-servers-for-revit/revit-mcp) project with additional tools and functionality improvements.

## Architecture

```mermaid
flowchart LR
    Client["MCP Client<br/>(Claude, Cline, etc.)"]
    Server["MCP Server<br/><code>server/</code>"]
    Plugin["Revit Plugin<br/><code>plugin/</code>"]
    CommandSet["Command Set<br/><code>commandset/</code>"]
    Revit["Revit API"]

    Client <-->|stdio| Server
    Server <-->|"TCP (loopback)"| Plugin
    Plugin -->|loads| CommandSet
    CommandSet -->|executes| Revit
```

The **MCP Server** (TypeScript) translates tool calls from AI clients into JSON-RPC messages and sends them over a loopback TCP connection. The **Revit Plugin** (C#) runs inside Revit, listens for those messages, and dispatches them to the **Command Set** (C#), which executes the actual Revit API operations and returns results back up the chain.

## Requirements

- **Node.js 20+** (for the MCP server)
- **Autodesk Revit 2020 - 2026** (any supported version)

## Quick Start (Using a Release)

1. Download the ZIP for your Revit version from the [Releases](https://github.com/AGSQ11/mcp-servers-for-revit/releases) page (e.g., `mcp-servers-for-revit-v1.0.0-Revit2025.zip`)

2. Extract the ZIP and copy the contents to your Revit addins folder:
   ```
   %AppData%\Autodesk\Revit\Addins\<your Revit version>\
   ```
   After copying you should have:
   ```
   Addins/2025/
   ├── mcp-servers-for-revit.addin
   └── revit_mcp_plugin/
       ├── RevitMCPPlugin.dll
       ├── ...
       └── Commands/
           └── RevitMCPCommandSet/
               ├── command.json
               └── 2025/
                   ├── RevitMCPCommandSet.dll
                   └── ...
   ```

3. Configure the MCP server in your AI client (see [MCP Server Setup](#mcp-server-setup))

4. Start Revit — if prompted about an unknown add-in, click **Always Load**

5. In Revit, open the **Add-Ins** tab, click **Settings** in the **Revit MCP Plugin** panel, enable the commands you want to use (including `send_code_to_revit`), and click **Save**

6. Click **Revit MCP Switch** in the same panel to start the listener. A "revitMCP" dialog saying "Open Server" appears, and the plugin writes the token the MCP server needs (see [Connection and Security](#connection-and-security)). Clicking the button again stops the listener and shows a "Close Server" dialog.

The listener does not start with Revit: repeat step 6 in every Revit session. Commands are loaded when the switch is turned on, so if you enable more commands later, turn the switch off and on again.

## MCP Server Setup

> [!WARNING]
> Do not use the npm package `mcp-server-for-revit` (`npx -y mcp-server-for-revit`). It is the upstream project's server, uses a different protocol, and does not work with this plugin. Build the server from this repository as described below.

The MCP server must run on the same Windows machine and under the same Windows user as Revit: the plugin listens on loopback only and writes the token to `%LOCALAPPDATA%\mcp-servers-for-revit\token`. A server running in WSL or on another host does not work.

Clone this repository and build the server (Node.js 20+):

```bash
git clone https://github.com/AGSQ11/mcp-servers-for-revit.git
cd mcp-servers-for-revit/server
npm install
npm run build
```

This produces `server\build\index.js`. Configure your client to run it with `node` and the full path to that file (the paths below are examples; use your own).

**Claude Code**

Run this in a **terminal** (not inside Claude Code):

```bash
claude mcp add mcp-server-for-revit -- node C:\path\to\mcp-servers-for-revit\server\build\index.js
```

**Claude Desktop**

Claude Desktop → Settings → Developer → Edit Config → `claude_desktop_config.json`:

```json
{
    "mcpServers": {
        "mcp-server-for-revit": {
            "command": "node",
            "args": ["C:\\path\\to\\mcp-servers-for-revit\\server\\build\\index.js"]
        }
    }
}
```

Restart Claude Desktop. When you see the hammer icon, the MCP server is connected.

![Claude Desktop connection](./assets/claude.png)

## Revit Plugin Setup

If using a release ZIP, the plugin is already included. For manual installation:

1. Build the plugin from `plugin/` (see [Development](#development))
2. Copy `mcp-servers-for-revit.addin` to `%AppData%\Autodesk\Revit\Addins\<version>\`
3. Copy the `revit_mcp_plugin/` folder to the same addins directory

## Command Set Setup

If using a release ZIP, the command set is pre-installed inside the plugin. For manual installation:

1. Build the command set from `commandset/` (see [Development](#development))
2. Inside the plugin's installation directory, create `Commands/RevitMCPCommandSet/<year>/`
3. Copy the built DLLs into that folder
4. Copy `command.json` (from repo root) into `Commands/RevitMCPCommandSet/`

## Connection and Security

- The Revit plugin listens on `127.0.0.1:8080` only (loopback); it is not reachable from other machines. The transport is raw TCP, not WebSocket or HTTP.
- Each time the **Revit MCP Switch** is turned on, the plugin writes a fresh random token to `%LOCALAPPDATA%\mcp-servers-for-revit\token`. The MCP server reads that file on every connection and sends the token with each request; requests without the correct token are rejected and the connection is closed.
- Each message is a frame: a 4-byte big-endian length followed by a UTF-8 JSON-RPC body (up to 64 MiB). The token is sent in a top-level `token` field of every request.
- The plugin does not check the server's version, so the Revit plugin/command set and the MCP server must come from the same release or commit. A server or plugin that uses a different protocol (such as the upstream npm package) will not work with this one.

## Supported Tools

| Tool | Description |
| ---- | ----------- |
| `get_current_view_info` | Get current active view info |
| `get_current_view_elements` | Get elements from the current active view |
| `get_available_family_types` | Get available family types in current project |
| `get_selected_elements` | Get currently selected elements |
| `get_material_quantities` | Calculate material quantities and takeoffs |
| `ai_element_filter` | Intelligent element querying tool for AI assistants |
| `analyze_model_statistics` | Analyze model complexity with element counts |
| `create_point_based_element` | Create point-based elements (door, window, furniture) |
| `create_line_based_element` | Create line-based elements (wall, beam, pipe) |
| `create_surface_based_element` | Create surface-based elements (floor, ceiling, roof) |
| `create_grid` | Create a grid system with smart spacing generation |
| `create_level` | Create levels at specified elevations |
| `create_room` | Create and place rooms at specified locations |
| `create_dimensions` | Create dimension annotations in the current view |
| `create_structural_framing_system` | Create a structural beam framing system |
| `delete_element` | Delete elements by ID |
| `operate_element` | Operate on elements (select, setColor, hide, etc.) |
| `color_elements` | Color elements based on a parameter value |
| `tag_all_walls` | Tag all walls in the current view |
| `tag_all_rooms` | Tag all rooms in the current view |
| `export_room_data` | Export all room data from the project |
| `store_project_data` | Store project metadata in local database |
| `store_room_data` | Store room metadata in local database |
| `query_stored_data` | Query stored project and room data |
| `send_code_to_revit` | Send C# code to Revit to execute |
| `say_hello` | Display a greeting dialog in Revit (connection test) |

## Using `send_code_to_revit`

`send_code_to_revit` runs a C# snippet inside Revit. The snippet is the body of this method:

```csharp
public static object Execute(Document document, UIDocument uiDocument, UIApplication uiApplication, object[] parameters)
```

- `document` is the active document, `uiDocument` the active `UIDocument` (for example the selection), `uiApplication` the `UIApplication`, and `parameters` the strings passed in the tool's `parameters` argument.
- `System`, `System.Linq`, `System.Collections.Generic`, `Autodesk.Revit.DB` and `Autodesk.Revit.UI` are already in scope. Compile errors report line numbers relative to the code you sent.
- The snippet must `return` a value on every path (`return null;` if there is nothing to return). Return plain data (strings, numbers, lists, anonymous objects), not Revit API objects such as `Element` or `Document`.
- `transactionMode`: `auto` (default) opens one transaction before the snippet and commits it afterwards, and rolls it back if the snippet throws. `none` opens no transaction, so the snippet must manage its own; it is the only mode that runs when no document is open (`document` and `uiDocument` are then `null`, `uiApplication` is still available).
- `timeoutSeconds` (1-1800, default 60): if Revit has not started the snippet by then (busy or showing a dialog), the call fails and the snippet is cancelled and will not run later. If the snippet is already running when time runs out, the call fails but the snippet keeps running and may still change the model.
- The serialized result is capped at 1,000,000 characters; beyond that the output is cut and the response reports `truncated=true`.

Read the document title (read-only, so use `transactionMode` `none`):

```csharp
return document.Title;
```

Count the walls in the model:

```csharp
var wallCount = new FilteredElementCollector(document)
    .OfClass(typeof(Wall))
    .ToElementIds()
    .Count;
return new { wallCount };
```

## Troubleshooting

| Message or symptom | Cause | What to do |
| ------------------ | ----- | ---------- |
| `Cannot read the Revit MCP token file at ... (missing, unreadable or empty)`, or `Cannot locate the Revit MCP token file: the LOCALAPPDATA environment variable is not set` | The plugin writes the token when the switch is turned on; the server reads it from `%LOCALAPPDATA%\mcp-servers-for-revit\token` of its own Windows user | Turn **Revit MCP Switch** on in Revit; run the server as the same Windows user as Revit |
| `connect to revit client failed` (or `连接到Revit客户端失败` after 5 seconds) | Nothing accepted the connection on `127.0.0.1:8080`: Revit is not running or the switch is off | Start Revit and turn the switch on |
| The dialog says "Open Server" but the server cannot connect | The plugin logs a failed start (for example if port 8080 is already in use) and still shows the dialog | Check the plugin log for `Failed to start socket service` |
| `Unauthorized: missing or invalid token` | The token the server sent does not match the one the running listener holds | Turn the switch off and on (a new token is written) and retry |
| `Frame of N bytes exceeds the maximum of 67108864 bytes`, or commands that never return | The client does not use the 4-byte length prefix this plugin expects, for example the upstream npm server. There is no version check | Use the server built from this repository, from the same release or commit as the plugin |
| `Method '<name>' not found` | The command is not loaded, for example because it is not enabled in **Settings** | Enable it in **Settings**, click **Save**, then turn the switch off and on |

The plugin writes a log file `mcp_<yyyyMMdd>.log` to the `Logs` folder next to `RevitMCPPlugin.dll` (inside the `revit_mcp_plugin` folder of the add-in).

## Testing

The test project uses [Nice3point.TUnit.Revit](https://github.com/Nice3point/RevitUnit) to run integration tests against a live Revit instance. No separate addin installation is required — the framework injects into the running Revit process automatically.

### Prerequisites

- **.NET 10 SDK** — required by Nice3point.Revit.Sdk 6.1.0. Install via `winget install Microsoft.DotNet.SDK.10`
- **Autodesk Revit 2026** (or 2025) — must be installed and licensed on your machine

### Running Tests

1. Open Revit 2026 (or 2025) and wait for it to fully load
2. Run the tests from the command line:

```bash
# For Revit 2026
dotnet test -c Debug.R26 -r win-x64 tests/commandset

# For Revit 2025
dotnet test -c Debug.R25 -r win-x64 tests/commandset
```

> **Note:** The `-r win-x64` flag is required on ARM64 machines because the Revit API assemblies are x64-only.

Alternatively, you can use `dotnet run`:

```bash
cd tests/commandset
dotnet run -c Debug.R26
```

### IDE Support

- **JetBrains Rider** — enable "Testing Platform support" in Settings > Build, Execution, Deployment > Unit Testing > Testing Platform
- **Visual Studio** — tests should be discoverable through the standard Test Explorer

### Test Structure

| Directory | Purpose |
|-----------|---------|
| `tests/commandset/AssemblyInfo.cs` | Global `[assembly: TestExecutor<RevitThreadExecutor>]` registration |
| `tests/commandset/Architecture/` | Tests for level and room creation commands |
| `tests/commandset/DataExtraction/` | Tests for model statistics, room data export, and material quantities |
| `tests/commandset/ColorSplashTests.cs` | Tests for color override functionality |
| `tests/commandset/TagRoomsTests.cs` | Tests for room tagging functionality |

### Writing New Tests

Test classes inherit from `RevitApiTest` and use TUnit's async assertion API:

```csharp
public class MyTests : RevitApiTest
{
    private static Document _doc;

    [Before(HookType.Class)]
    [HookExecutor<RevitThreadExecutor>]
    public static void Setup()
    {
        _doc = Application.NewProjectDocument(UnitSystem.Imperial);
    }

    [After(HookType.Class)]
    [HookExecutor<RevitThreadExecutor>]
    public static void Cleanup()
    {
        _doc?.Close(false);
    }

    [Test]
    public async Task MyTest_Condition_ExpectedResult()
    {
        var elements = new FilteredElementCollector(_doc)
            .WhereElementIsNotElementType()
            .ToElements();

        await Assert.That(elements.Count).IsGreaterThan(0);
    }
}
```

## Development

### MCP Server

```bash
cd server
npm install
npm run build
```

The server compiles TypeScript to `server/build/`. During development you can run it directly with `npx tsx server/src/index.ts`.

### Revit Plugin + Command Set

Open `mcp-servers-for-revit.sln` in Visual Studio. The solution contains both the plugin and command set projects. Build configurations target Revit 2020-2026:

- **Revit 2020-2024**: .NET Framework 4.8 (`Release R20` through `Release R24`)
- **Revit 2025-2026**: .NET 8 (`Release R25`, `Release R26`)

Building the solution automatically assembles the complete deployable layout in `plugin/bin/AddIn <year> <config>/` - the command set is copied into the plugin's `Commands/` folder as part of the build.

## Project Structure

```
mcp-servers-for-revit/
├── mcp-servers-for-revit.sln    # Combined solution (plugin + commandset + tests)
├── command.json     # Command set manifest
├── server/          # MCP server (TypeScript) - tools exposed to AI clients
├── plugin/          # Revit add-in (C#) - TCP listener bridge inside Revit
├── commandset/      # Command implementations (C#) - Revit API operations
├── tests/           # Integration tests (C#) - TUnit tests against live Revit
├── assets/          # Images for documentation
├── .github/         # CI/CD workflows
├── LICENSE
└── README.md
```

## Releasing

A single version drives the entire release. The [release workflow](.github/workflows/release.yml) automatically:

- Builds the Revit plugin + command set for Revit 2020-2026
- Creates a GitHub release with `mcp-servers-for-revit-vX.Y.Z-Revit<year>.zip` assets
- Tries to publish the MCP server to npm as `mcp-server-for-revit`, after the GitHub release has been created (see the note below)

To create a release, bump the version to `X.Y.Z` in a pull request (`server/package.json`, `server/package-lock.json`, and `AssemblyVersion` / `AssemblyFileVersion` in `plugin/Properties/AssemblyInfo.cs` as `X.Y.Z.0`) and merge it to `main`. When the merge changes `server/package.json` or `plugin/Properties/AssemblyInfo.cs`, the workflow runs; if tag `vX.Y.Z` does not exist yet, it creates the release and the tag, then runs the npm step. If the tag already exists, or the plugin and server versions differ, nothing is released (a version mismatch fails the run). You can also start the workflow by hand from the Actions tab (**Run workflow**, on `main`).

The tag path still works. Run the bump script, which updates the three files, commits and tags:

```powershell
./scripts/release.ps1 -Version X.Y.Z
```

then push to trigger the workflow:

```bash
git push origin main --tags
```

> [!NOTE]
> The npm step publishes only when npm [trusted publishing](https://docs.npmjs.com/trusted-publishers/) (OIDC, no npm token) is configured for this repository and the package name. It is not configured for this repository at the moment, so no npm package is published from it. The GitHub release is created before the npm step, so the release and its ZIP assets do not depend on npm.

## Acknowledgements

This project is a fork of the work by the [mcp-servers-for-revit](https://github.com/mcp-servers-for-revit) team. The original repositories:

- [revit-mcp](https://github.com/mcp-servers-for-revit/revit-mcp) - MCP server
- [revit-mcp-plugin](https://github.com/mcp-servers-for-revit/revit-mcp-plugin) - Revit plugin
- [revit-mcp-commandset](https://github.com/mcp-servers-for-revit/revit-mcp-commandset) - Command set

Thank you to the original authors for creating the foundation that this project builds upon.

## License

[MIT](LICENSE)
