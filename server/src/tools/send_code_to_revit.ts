import { z } from "zod";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { withRevitConnection } from "../utils/ConnectionManager.js";

const transactionModeSchema = z
  .enum(["auto", "none"])
  .default("auto")
  .describe(
    "How the snippet should interact with Revit transactions. 'auto' (default): the server opens one transaction before your code runs and commits it after your code returns; if your code throws, the transaction is rolled back. 'none': no transaction is opened, so your code must open and commit its own (for example `using (var t = new Transaction(document, \"name\")) { t.Start(); ...; t.Commit(); }`); it is also the only mode that runs when no document is open. Use it for read-only code or when you manage transactions yourself."
  );

// Extra time Node waits beyond the Revit-side timeout, so Node never gives up first.
const NODE_TIMEOUT_MARGIN_MS = 30000;

export function registerSendCodeToRevitTool(server: McpServer) {
  server.tool(
    "send_code_to_revit",
    "Send C# code to Revit for execution. Your code is the BODY of this method: `public static object Execute(Document document, UIDocument uiDocument, UIApplication uiApplication, object[] parameters)`. Available objects: `document` (the active Autodesk.Revit.DB.Document), `uiDocument` (the active UIDocument, e.g. for the selection), `uiApplication` (the UIApplication), and `parameters` (the strings passed in the `parameters` argument). The code MUST `return` a value on every path (use `return null;` if there is nothing to return); the value is serialized to JSON and sent back. Usings already in scope: System, System.Linq, System.Collections.Generic, Autodesk.Revit.DB, Autodesk.Revit.UI. Line numbers in compile errors refer to the code you sent (line 1 is your first line). Runtime errors report the exception type, message and stack trace. Return plain data (strings, numbers, lists, dictionaries, anonymous objects with only the fields you need), not Revit API objects such as Element or Document: serializing those walks huge object graphs. Output is cut at 1,000,000 characters: serialization stops there, the response reports truncated=true, and the full length is unknown (originalLength is -1). If no document is open, `document` and `uiDocument` are null: use transactionMode \"none\" (for example to open a file with `uiApplication`); in the default \"auto\" mode the call fails with a clear error instead.",
    {
      code: z
        .string()
        .describe(
          "The C# code to execute in Revit. This code will be inserted into the body of the Execute method (see the tool description) and must return a value."
        ),
      parameters: z
        .array(z.string())
        .optional()
        .describe(
          "Optional execution parameters that will be passed to your code"
        ),
      transactionMode: transactionModeSchema,
      timeoutSeconds: z
        .number()
        .int()
        .min(1)
        .max(1800)
        .default(60)
        .describe(
          "How long to wait for the snippet, in seconds (1-1800, default 60). If Revit has not started the snippet by then (Revit busy or showing a dialog), the call fails and the snippet is cancelled: it will not run later. If the snippet is already running when time runs out, the call fails but the snippet keeps running in Revit and may still complete and change the model."
        ),
    },
    async (args, extra) => {
      const params = {
        code: args.code,
        parameters: args.parameters || [],
        transactionMode: args.transactionMode,
        timeoutSeconds: args.timeoutSeconds,
      };

      try {
        const response = await withRevitConnection(async (revitClient) => {
          return await revitClient.sendCommand(
            "send_code_to_revit",
            params,
            args.timeoutSeconds * 1000 + NODE_TIMEOUT_MARGIN_MS
          );
        });

        // The plugin reports snippet failures as success:false inside a normal result.
        if (response && response.success === false) {
          return {
            isError: true,
            content: [
              {
                type: "text",
                text: `Code execution failed: ${
                  response.errorMessage || "unknown error (no message returned by Revit)"
                }`,
              },
            ],
          };
        }

        const truncationNote =
          response && response.truncated
            ? `WARNING: the result was truncated by Revit (${
                response.originalLength >= 0
                  ? `original length ${response.originalLength} characters`
                  : "serialization stopped at the length limit, full length unknown"
              }). The Result below is incomplete.\n`
            : "";
        const notes =
          response && response.serializationNotes
            ? `Serialization notes: ${response.serializationNotes}\n`
            : "";

        // response.result is itself a JSON string: print it decoded and pretty-printed,
        // or as the raw string when it does not parse (for example a truncated result).
        let resultText: string;
        if (response && typeof response.result === "string") {
          try {
            resultText = JSON.stringify(JSON.parse(response.result), null, 2);
          } catch {
            resultText = response.result;
          }
        } else {
          resultText = JSON.stringify(response, null, 2);
        }

        return {
          content: [
            {
              type: "text",
              text: `Code execution successful!\n${truncationNote}${notes}Result:\n${resultText}`,
            },
          ],
        };
      } catch (error) {
        return {
          isError: true,
          content: [
            {
              type: "text",
              text: `Code execution failed: ${
                error instanceof Error ? error.message : String(error)
              }`,
            },
          ],
        };
      }
    }
  );
}
