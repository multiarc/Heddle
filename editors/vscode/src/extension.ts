import * as path from 'path';
import * as fs from 'fs';
import { execFileSync } from 'child_process';
import * as vscode from 'vscode';
import {
  LanguageClient,
  LanguageClientOptions,
  ServerOptions,
  TransportKind
} from 'vscode-languageclient/node';

let client: LanguageClient | undefined;
const PINNED_VERSION = '3.0.0';
const INSTALL_HINT =
  `Heddle language server not found. Set heddle.server.path or run dotnet tool install --global Heddle.LanguageServer --version ${PINNED_VERSION}`;

export function activate(context: vscode.ExtensionContext): void {
  const output = vscode.window.createOutputChannel('Heddle Language Server', { log: true });
  const configFile = vscode.workspace.createFileSystemWatcher('**/.heddle-lsp.json');
  const reconfigure = () => client?.sendNotification('workspace/didChangeConfiguration', {
    settings: readSettings()
  });
  context.subscriptions.push(
    output,
    configFile,
    configFile.onDidCreate(reconfigure),
    configFile.onDidChange(reconfigure),
    configFile.onDidDelete(reconfigure),
    vscode.workspace.onDidChangeConfiguration(event => {
      if (event.affectsConfiguration('heddle.model') || event.affectsConfiguration('heddle.workspace') ||
          event.affectsConfiguration('heddle.compile')) {
        return reconfigure();
      }
    }),
    vscode.commands.registerCommand('heddle.restartServer', async () => {
      await deactivate();
      start(context, output);
    })
  );
  start(context, output);
}

export async function deactivate(): Promise<void> {
  if (client) {
    await client.stop();
    client = undefined;
  }
}

function start(context: vscode.ExtensionContext, output: vscode.LogOutputChannel): void {
  const server = discoverServer(context);
  if (typeof server === 'string') {
    // Report discovery failures once and keep TextMate coloring active.
    output.error(server);
    void vscode.window.showErrorMessage(server);
    return;
  }

  const clientOptions: LanguageClientOptions = {
    documentSelector: [{ scheme: 'file', language: 'heddle' }],
    initializationOptions: readSettings(),
    outputChannel: output
  };

  client = new LanguageClient('heddle', 'Heddle Language Server', server, clientOptions);
  client.start();
}

function readSettings(): Record<string, unknown> {
  const config = vscode.workspace.getConfiguration('heddle');
  const mode = config.get<string>('compile.expressionMode', 'native');
  return {
    assemblies: config.get<string[]>('model.assemblies', []),
    rootPath: config.get<string>('workspace.rootPath', ''),
    outputProfile: config.get<string>('compile.outputProfile', 'html'),
    expressionMode: mode,
    fileNamePostfix: config.get<string>('compile.fileNamePostfix', ''),
    trimDirectiveLines: config.get<boolean>('compile.trimDirectiveLines', true),
    maxRecursionCount: config.get<number>('compile.maxRecursionCount', 100)
  };
}

function discoverServer(context: vscode.ExtensionContext): ServerOptions | string {
  const config = vscode.workspace.getConfiguration('heddle');

  // 1. Explicit path setting — an explicit setting must not be silently overridden.
  const explicit = config.get<string>('server.path', '').trim();
  if (explicit) {
    return launch(explicit);
  }

  try {
    const runtimes = execFileSync('dotnet', ['--list-runtimes'], { encoding: 'utf8' });
    if (!runtimes.includes('Microsoft.NETCore.App 10.')) {
      return 'The .NET 10 runtime was not found. Install it and restart the Heddle language server.';
    }
  } catch {
    return 'Could not run dotnet --list-runtimes. Install the .NET 10 runtime, check that dotnet is on PATH and restart VS Code.';
  }

  // 2. Bundled server (per-RID publish output under server/).
  const bundled = context.asAbsolutePath(path.join('server', 'Heddle.LanguageServer.dll'));
  if (fs.existsSync(bundled)) {
    return launch(bundled);
  }

  // 3. Resolve the global tool before starting the client so a missing tool gets the install hint.
  const windows = process.platform === 'win32';
  const tool = windows ? 'heddle-lsp.exe' : 'heddle-lsp';
  for (const entry of (process.env.PATH || '').split(path.delimiter)) {
    const dir = windows ? entry.replace(/^"(.*)"$/, '$1') : entry;
    // A global tool must not be resolved relative to an open workspace.
    if (!path.isAbsolute(dir)) continue;
    const candidate = path.join(dir, tool);
    try {
      fs.accessSync(candidate, fs.constants.X_OK);
      if (fs.statSync(candidate).isFile()) return launch(candidate);
    } catch {
      // Missing or inaccessible PATH entry. Keep looking.
    }
  }
  return INSTALL_HINT;
}

function launch(serverPath: string): ServerOptions {
  if (serverPath.toLowerCase().endsWith('.dll')) {
    return { command: 'dotnet', args: ['exec', serverPath], transport: TransportKind.stdio };
  }
  return { command: serverPath, args: [], transport: TransportKind.stdio };
}
