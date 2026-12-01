using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Models.JsonRPC;
using RevitMCPSDK.API.Interfaces;
using revit_mcp_plugin.Configuration;
using revit_mcp_plugin.Utils;

namespace revit_mcp_plugin.Core
{
    public class SocketService
    {
        private static SocketService _instance;
        private TcpListener _listener;
        private Thread _listenerThread;
        private bool _isRunning;
        private int _port = 8080;
        // 单帧最大字节数 (64 MB)
        // Maximum size of one frame in bytes (64 MB).
        private const int MaxFrameBytes = 64 * 1024 * 1024;
        // 共享令牌，仅在监听器绑定成功后生成
        // Shared token, generated only after the listener has bound successfully.
        private string _token;
        private UIApplication _uiApp;
        private ICommandRegistry _commandRegistry;
        private ILogger _logger;
        private CommandExecutor _commandExecutor;

        public static SocketService Instance
        {
            get
            {
                if(_instance == null)
                    _instance = new SocketService();
                return _instance;
            }
        }

        private SocketService()
        {
            _commandRegistry = new RevitCommandRegistry();
            _logger = new Logger();
        }

        public bool IsRunning => _isRunning;

        public int Port
        {
            get => _port;
            set => _port = value;
        }

        // 初始化
        // Initialization.
        public void Initialize(UIApplication uiApp)
        {
            _uiApp = uiApp;

            // 初始化事件管理器
            // Initialize ExternalEventManager
            ExternalEventManager.Instance.Initialize(uiApp, _logger);

            // 记录当前 Revit 版本
            // Get the current Revit version.
            var versionAdapter = new RevitMCPSDK.API.Utils.RevitVersionAdapter(_uiApp.Application);
            string currentVersion = versionAdapter.GetRevitVersion();
            _logger.Info("当前 Revit 版本: {0}\nCurrent Revit version: {0}", currentVersion);



            // 创建命令执行器
            // Create CommandExecutor
            _commandExecutor = new CommandExecutor(_commandRegistry, _logger);

            // 加载配置并注册命令
            // Load configuration and register commands.
            ConfigurationManager configManager = new ConfigurationManager(_logger);
            configManager.LoadConfiguration();
            

            //// 从配置中读取服务端口
            //// Read the service port from the configuration.
            //if (configManager.Config.Settings.Port > 0)
            //{
            //    _port = configManager.Config.Settings.Port;
            //}
            _port = 8080; // 固定端口号 - Hard-wired port number.

            // 加载命令
            // Load command.
            CommandManager commandManager = new CommandManager(
                _commandRegistry, _logger, configManager, _uiApp);
            commandManager.LoadCommands();

            _logger.Info($"Socket service initialized on port {_port}");
        }

        public void Start()
        {
            if (_isRunning) return;

            try
            {
                _isRunning = true;
                // 仅监听本机回环地址
                // Listen on the loopback address only.
                _listener = new TcpListener(IPAddress.Loopback, _port);
                // TcpListener 默认不独占端口(.NET Framework 4.8 与 .NET 8 均如此)，需显式设置，防止其他进程共享该端口
                // TcpListener does not use the port exclusively by default (on both .NET Framework 4.8 and
                // .NET 8), so set it explicitly to stop another process from sharing the port.
                _listener.ExclusiveAddressUse = true;
                _listener.Start();

                // 绑定成功后才生成并写入令牌，避免第二个 Revit 实例绑定失败时覆盖第一个实例的令牌
                // Write the token only after the bind succeeded, so a second Revit instance that
                // fails to bind does not overwrite the token of the first one.
                _token = GenerateAndWriteToken();

                _listenerThread = new Thread(ListenForClients)
                {
                    IsBackground = true
                };
                _listenerThread.Start();              
            }
            catch (Exception ex)
            {
                _isRunning = false;
                _token = null;
                try { _listener?.Stop(); } catch (Exception) { }
                _listener = null;
                _logger.Error("Failed to start socket service: {0}", ex.Message);
            }
        }

        // 生成 32 字节随机令牌(十六进制)并写入 %LOCALAPPDATA%\mcp-servers-for-revit\token
        // Generate a 32-byte random token (hex) and write it to %LOCALAPPDATA%\mcp-servers-for-revit\token.
        private static string GenerateAndWriteToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
            {
                sb.Append(b.ToString("x2"));
            }
            string token = sb.ToString();

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "mcp-servers-for-revit");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "token"), token, new UTF8Encoding(false));
            return token;
        }

        public void Stop()
        {
            if (!_isRunning) return;

            try
            {
                _isRunning = false;

                _listener?.Stop();
                _listener = null;

                if(_listenerThread!=null && _listenerThread.IsAlive)
                {
                    _listenerThread.Join(1000);
                }
            }
            catch (Exception)
            {
                // log error
            }
        }

        private void ListenForClients()
        {
            try
            {
                while (_isRunning)
                {
                    TcpClient client = _listener.AcceptTcpClient();

                    Thread clientThread = new Thread(HandleClientCommunication)
                    {
                        IsBackground = true
                    };
                    clientThread.Start(client);
                }
            }
            catch (SocketException)
            {
                
            }
            catch(Exception)
            {
                // log
            }
        }

        private void HandleClientCommunication(object clientObj)
        {
            TcpClient tcpClient = (TcpClient)clientObj;
            NetworkStream stream = tcpClient.GetStream();

            try
            {
                while (_isRunning && tcpClient.Connected)
                {
                    // 读取客户端消息 (4 字节大端长度 + UTF-8 JSON)
                    // Read client messages (4-byte big-endian length + UTF-8 JSON).
                    byte[] frame;

                    try
                    {
                        frame = ReadFrame(stream);
                    }
                    catch (IOException)
                    {
                        // 客户端断开连接
                        // Client disconnected.
                        break;
                    }
                    catch (InvalidDataException ex)
                    {
                        // 帧过大: 返回错误并断开
                        // Frame too large: send an error and disconnect.
                        WriteFrame(stream, CreateErrorResponse(null, JsonRPCErrorCodes.InvalidRequest, ex.Message), null);
                        break;
                    }

                    if (frame == null)
                    {
                        // 客户端断开连接
                        // Client disconnected.
                        break;
                    }

                    string message = Encoding.UTF8.GetString(frame);

                    // 分发前先校验令牌；失败则返回错误并关闭连接，不执行任何命令
                    // Check the token before any dispatch; on failure send an error and close, run nothing.
                    string requestId;
                    if (!IsAuthorized(message, out requestId))
                    {
                        WriteFrame(stream, CreateErrorResponse(requestId, JsonRPCErrorCodes.Unauthorized,
                            "Unauthorized: missing or invalid token"), requestId);
                        break;
                    }

                    // 不记录消息内容，因为其中包含令牌
                    // The message content is not logged because it carries the token.
                    System.Diagnostics.Trace.WriteLine($"收到消息: {frame.Length} 字节\nReceived message: {frame.Length} bytes");

                    string response = ProcessJsonRPCRequest(message);

                    // 发送响应
                    // Send response.
                    WriteFrame(stream, response, requestId);
                }
            }
            catch(Exception)
            {
                // log
            }
            finally
            {
                tcpClient.Close();
            }
        }

        // 读取一个完整的帧；连接在帧边界处关闭时返回 null
        // Read one complete frame; returns null if the connection closed on a frame boundary.
        private static byte[] ReadFrame(Stream stream)
        {
            byte[] header = new byte[4];
            int got = ReadFully(stream, header, 4);
            if (got == 0) return null;
            if (got < 4) throw new IOException("Connection closed in the middle of a frame header");

            long length = ((long)header[0] << 24) | ((long)header[1] << 16) | ((long)header[2] << 8) | header[3];
            if (length > MaxFrameBytes)
            {
                // 先检查长度再分配内存
                // Check the length before allocating.
                throw new InvalidDataException(
                    $"Frame of {length} bytes exceeds the maximum of {MaxFrameBytes} bytes");
            }

            byte[] body = new byte[length];
            if (ReadFully(stream, body, (int)length) < length)
                throw new IOException("Connection closed in the middle of a frame");
            return body;
        }

        private static int ReadFully(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        // 写入一个帧；响应超过最大帧大小时改发错误响应
        // Write one frame; if the response exceeds the maximum frame size, send an error instead.
        private void WriteFrame(Stream stream, string json, string requestId)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            if (payload.Length > MaxFrameBytes)
            {
                payload = Encoding.UTF8.GetBytes(CreateErrorResponse(requestId, JsonRPCErrorCodes.InternalError,
                    $"Response of {payload.Length} bytes exceeds the maximum frame size of {MaxFrameBytes} bytes"));
            }

            // 头部和正文合并为一次写入
            // Header and body go out in a single write.
            byte[] frame = new byte[4 + payload.Length];
            frame[0] = (byte)(payload.Length >> 24);
            frame[1] = (byte)(payload.Length >> 16);
            frame[2] = (byte)(payload.Length >> 8);
            frame[3] = (byte)payload.Length;
            Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
            stream.Write(frame, 0, frame.Length);
        }

        // 校验请求对象顶层的 "token" 字段；同时尽量取出请求 ID 以便返回错误
        // Check the top-level "token" field of the request; also extract the request id, if any, for error replies.
        private bool IsAuthorized(string message, out string requestId)
        {
            requestId = null;
            string supplied = null;

            try
            {
                JObject obj = JObject.Parse(message);

                JToken id = obj["id"];
                if (id != null && id.Type != JTokenType.Null)
                    requestId = id.ToString();

                JToken tokenField = obj["token"];
                if (tokenField != null && tokenField.Type == JTokenType.String)
                    supplied = (string)tokenField;
            }
            catch (JsonException)
            {
                // 无法解析即视为未授权
                // Unparseable counts as unauthorized.
            }

            return FixedTimeEquals(_token, supplied);
        }

        // 常量时间比较 (net48 没有 CryptographicOperations.FixedTimeEquals)
        // Constant-time comparison (CryptographicOperations.FixedTimeEquals does not exist on net48).
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static bool FixedTimeEquals(string expected, string supplied)
        {
            if (expected == null || supplied == null) return false;

            byte[] a = Encoding.UTF8.GetBytes(expected);
            byte[] b = Encoding.UTF8.GetBytes(supplied);

            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ (i < b.Length ? b[i] : 0);
            }
            return diff == 0;
        }

        private string ProcessJsonRPCRequest(string requestJson)
        {
            JsonRPCRequest request;

            try
            {
                // 解析JSON-RPC请求
                // Parse JSON-RPC requests.
                request = JsonConvert.DeserializeObject<JsonRPCRequest>(requestJson);

                // 验证请求格式是否有效
                // Verify that the request format is valid.
                if (request == null || !request.IsValid())
                {
                    return CreateErrorResponse(
                        null,
                        JsonRPCErrorCodes.InvalidRequest,
                        "Invalid JSON-RPC request"
                    );
                }

                // 查找命令
                // Search for the command in the registry.
                if (!_commandRegistry.TryGetCommand(request.Method, out var command))
                {
                    return CreateErrorResponse(request.Id, JsonRPCErrorCodes.MethodNotFound,
                        $"Method '{request.Method}' not found");
                }

                // 执行命令
                // Execute command.
                try
                {                
                    object result = command.Execute(request.GetParamsObject(), request.Id);

                    return CreateSuccessResponse(request.Id, result);
                }
                catch (Exception ex)
                {
                    return CreateErrorResponse(request.Id, JsonRPCErrorCodes.InternalError, ex.Message);
                }
            }
            catch (JsonException)
            {
                // JSON解析错误
                // JSON parsing error.
                return CreateErrorResponse(
                    null,
                    JsonRPCErrorCodes.ParseError,
                    "Invalid JSON"
                );
            }
            catch (Exception ex)
            {
                // 处理请求时的其他错误
                // Catch other errors produced when processing requests.
                return CreateErrorResponse(
                    null,
                    JsonRPCErrorCodes.InternalError,
                    $"Internal error: {ex.Message}"
                );
            }
        }

        private string CreateSuccessResponse(string id, object result)
        {
            var response = new JsonRPCSuccessResponse
            {
                Id = id,
                Result = result is JToken jToken ? jToken : JToken.FromObject(result)
            };

            return response.ToJson();
        }

        private string CreateErrorResponse(string id, int code, string message, object data = null)
        {
            var response = new JsonRPCErrorResponse
            {
                Id = id,
                Error = new JsonRPCError
                {
                    Code = code,
                    Message = message,
                    Data = data != null ? JToken.FromObject(data) : null
                }
            };

            return response.ToJson();
        }
    }
}
