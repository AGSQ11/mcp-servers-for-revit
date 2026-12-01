import * as fs from "fs";
import * as path from "path";
import { RevitClientConnection } from "./SocketClient.js";

// Mutex to serialize all Revit connections - prevents race conditions
// when multiple requests are made in parallel
let connectionMutex: Promise<void> = Promise.resolve();

/**
 * Read the shared token the Revit plugin writes when the Revit MCP switch is turned on.
 * The token is never logged or included in error messages.
 */
function readRevitToken(): string {
  const hint =
    'The Revit plugin writes it when the "Revit MCP Switch" button is turned on in Revit. ' +
    "Turn the switch on in Revit and try again.";
  const localAppData = process.env.LOCALAPPDATA;
  if (!localAppData) {
    throw new Error(
      "Cannot locate the Revit MCP token file: the LOCALAPPDATA environment variable is not set. " +
        "The file should be at %LOCALAPPDATA%\\mcp-servers-for-revit\\token. " +
        hint
    );
  }
  const tokenPath = path.join(localAppData, "mcp-servers-for-revit", "token");
  let token = "";
  try {
    token = fs.readFileSync(tokenPath, "utf8").trim();
  } catch {
    // fall through to the error below
  }
  if (!token) {
    throw new Error(
      `Cannot read the Revit MCP token file at ${tokenPath} (missing, unreadable or empty). ${hint}`
    );
  }
  return token;
}

/**
 * 连接到Revit客户端并执行操作
 * @param operation 连接成功后要执行的操作函数
 * @returns 操作的结果
 */
export async function withRevitConnection<T>(
  operation: (client: RevitClientConnection) => Promise<T>
): Promise<T> {
  // Wait for any pending connection to complete before starting a new one
  const previousMutex = connectionMutex;
  let releaseMutex: () => void;
  connectionMutex = new Promise<void>((resolve) => {
    releaseMutex = resolve;
  });
  await previousMutex;

  // Read the token on every connect (the plugin generates a new one each time the switch is turned on)
  let token: string;
  try {
    token = readRevitToken();
  } catch (error) {
    releaseMutex!();
    throw error;
  }

  const revitClient = new RevitClientConnection("127.0.0.1", 8080, token);

  try {
    // 连接到Revit客户端
    if (!revitClient.isConnected) {
      await new Promise<void>((resolve, reject) => {
        const onConnect = () => {
          revitClient.socket.removeListener("connect", onConnect);
          revitClient.socket.removeListener("error", onError);
          resolve();
        };

        const onError = (error: any) => {
          revitClient.socket.removeListener("connect", onConnect);
          revitClient.socket.removeListener("error", onError);
          reject(new Error("connect to revit client failed"));
        };

        revitClient.socket.on("connect", onConnect);
        revitClient.socket.on("error", onError);

        revitClient.connect();

        setTimeout(() => {
          revitClient.socket.removeListener("connect", onConnect);
          revitClient.socket.removeListener("error", onError);
          reject(new Error("连接到Revit客户端失败"));
        }, 5000);
      });
    }

    // 执行操作
    return await operation(revitClient);
  } finally {
    // 断开连接
    revitClient.disconnect();
    // Release the mutex so the next request can proceed
    releaseMutex!();
  }
}
