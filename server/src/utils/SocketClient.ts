import * as net from "net";

// Maximum size of one frame (4-byte big-endian length prefix + UTF-8 JSON body), in bytes.
const MAX_FRAME_BYTES = 64 * 1024 * 1024;

export class RevitClientConnection {
  host: string;
  port: number;
  token?: string;
  socket: net.Socket;
  isConnected: boolean = false;
  responseCallbacks: Map<string, (response: string) => void> = new Map();
  // Received bytes not yet consumed as a full frame (Buffers, not strings:
  // multi-byte UTF-8 characters can be split across TCP chunks).
  private chunks: Buffer[] = [];
  private bufferedBytes: number = 0;
  // Body length of the frame being received, once its 4-byte header has been read.
  private expectedFrameLength: number | null = null;

  constructor(host: string, port: number, token?: string) {
    this.host = host;
    this.port = port;
    this.token = token;
    this.socket = new net.Socket();
    this.setupSocketListeners();
  }

  private setupSocketListeners(): void {
    this.socket.on("connect", () => {
      this.isConnected = true;
    });

    this.socket.on("data", (data) => {
      // 将接收到的数据添加到缓冲区
      this.chunks.push(data);
      this.bufferedBytes += data.length;

      // 尝试解析完整的响应帧
      this.processBuffer();
    });

    this.socket.on("close", () => {
      this.isConnected = false;
      this.failPending("Connection to Revit closed before a response was received");
    });

    this.socket.on("error", (error) => {
      console.error("RevitClientConnection error:", error);
      this.isConnected = false;
    });
  }

  private processBuffer(): void {
    // Frame format: 4-byte big-endian unsigned length, then that many bytes of UTF-8 JSON.
    while (true) {
      if (this.expectedFrameLength === null) {
        if (this.bufferedBytes < 4) {
          return;
        }
        const all = Buffer.concat(this.chunks, this.bufferedBytes);
        const length = all.readUInt32BE(0);
        if (length > MAX_FRAME_BYTES) {
          // Reject before allocating anything for the body.
          this.chunks = [];
          this.bufferedBytes = 0;
          this.failPending(
            `Response frame of ${length} bytes exceeds the maximum of ${MAX_FRAME_BYTES} bytes`
          );
          this.socket.destroy();
          return;
        }
        this.expectedFrameLength = length;
        const rest = all.subarray(4);
        this.chunks = rest.length > 0 ? [rest] : [];
        this.bufferedBytes = rest.length;
      }

      if (this.bufferedBytes < this.expectedFrameLength) {
        return;
      }

      const all = Buffer.concat(this.chunks, this.bufferedBytes);
      const body = all.subarray(0, this.expectedFrameLength);
      const rest = all.subarray(this.expectedFrameLength);
      this.chunks = rest.length > 0 ? [rest] : [];
      this.bufferedBytes = rest.length;
      this.expectedFrameLength = null;

      this.handleResponse(body.toString("utf8"));
    }
  }

  // Fail every call that is still waiting for a response.
  private failPending(message: string): void {
    for (const [id, callback] of Array.from(this.responseCallbacks)) {
      this.responseCallbacks.delete(id);
      callback(
        JSON.stringify({ jsonrpc: "2.0", id, error: { code: -32000, message } })
      );
    }
  }

  public connect(): boolean {
    if (this.isConnected) {
      return true;
    }

    try {
      this.socket.connect(this.port, this.host);
      return true;
    } catch (error) {
      console.error("Failed to connect:", error);
      return false;
    }
  }

  public disconnect(): void {
    this.socket.end();
    this.isConnected = false;
  }

  private generateRequestId(): string {
    return Date.now().toString() + Math.random().toString().substring(2, 8);
  }

  private handleResponse(responseData: string): void {
    try {
      const response = JSON.parse(responseData);
      // 从响应中获取ID
      const requestId = response.id || "default";

      const callback = this.responseCallbacks.get(requestId);
      if (callback) {
        callback(responseData);
        this.responseCallbacks.delete(requestId);
      }
    } catch (error) {
      console.error("Error parsing response:", error);
    }
  }

  public sendCommand(
    command: string,
    params: any = {},
    timeoutMs: number = 120000
  ): Promise<any> {
    return new Promise((resolve, reject) => {
      try {
        if (!this.isConnected) {
          this.connect();
        }

        // 生成请求ID
        const requestId = this.generateRequestId();

        // 创建符合JSON-RPC标准的请求对象
        const commandObj = {
          jsonrpc: "2.0",
          method: command,
          params: params,
          id: requestId,
          token: this.token,
        };

        // 设置超时
        let timer: ReturnType<typeof setTimeout> | undefined;

        // 存储回调函数
        this.responseCallbacks.set(requestId, (responseData) => {
          clearTimeout(timer);
          try {
            const response = JSON.parse(responseData);
            if (response.error) {
              reject(
                new Error(response.error.message || "Unknown error from Revit")
              );
            } else {
              resolve(response.result);
            }
          } catch (error) {
            if (error instanceof Error) {
              reject(new Error(`Failed to parse response: ${error.message}`));
            } else {
              reject(new Error(`Failed to parse response: ${String(error)}`));
            }
          }
        });

        // 发送命令: 4-byte big-endian length prefix, then the UTF-8 JSON body
        const body = Buffer.from(JSON.stringify(commandObj), "utf8");
        if (body.length > MAX_FRAME_BYTES) {
          this.responseCallbacks.delete(requestId);
          reject(
            new Error(
              `Request of ${body.length} bytes exceeds the maximum frame size of ${MAX_FRAME_BYTES} bytes`
            )
          );
          return;
        }
        const frame = Buffer.alloc(4 + body.length);
        frame.writeUInt32BE(body.length, 0);
        body.copy(frame, 4);
        this.socket.write(frame);

        timer = setTimeout(() => {
          if (this.responseCallbacks.has(requestId)) {
            this.responseCallbacks.delete(requestId);
            reject(
              new Error(
                `Command timed out after ${timeoutMs / 1000} seconds: ${command}`
              )
            );
          }
        }, timeoutMs);
      } catch (error) {
        reject(error);
      }
    });
  }
}
