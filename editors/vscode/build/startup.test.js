// Exercise the activation path without changing the host's PATH or launching VS Code or dotnet.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const vm = require('node:vm');
const { transformSync } = require('esbuild');

const source = fs.readFileSync(path.join(__dirname, '../src/extension.ts'), 'utf8');
const { code } = transformSync(source, { loader: 'ts', format: 'cjs', platform: 'node' });

function activate({ runtime = 'Microsoft.NETCore.App 10.0.0', explicit = '', bundled = true, tool = false } = {}) {
  const alerts = [];
  const servers = [];
  const toolDir = path.resolve('test tools');
  const toolPath = path.join(toolDir, process.platform === 'win32' ? 'heddle-lsp.exe' : 'heddle-lsp');
  const commands = {};
  const noop = () => {};
  const modules = {
    path,
    fs: {
      constants: fs.constants,
      existsSync: () => bundled,
      accessSync(file) { if (!tool || file !== toolPath) throw new Error('not found'); },
      statSync: () => ({ isFile: () => true })
    },
    child_process: {
      execFileSync() {
        if (runtime === null) throw new Error('dotnet missing');
        return runtime;
      }
    },
    vscode: {
      workspace: {
        createFileSystemWatcher: () => ({ onDidChange: noop, onDidCreate: noop, onDidDelete: noop }),
        onDidChangeConfiguration: noop,
        getConfiguration: () => ({ get: (name, fallback) => name === 'server.path' ? explicit : fallback })
      },
      window: {
        createOutputChannel: () => ({ error: noop }),
        showErrorMessage: message => alerts.push(message)
      },
      commands: { registerCommand: (id, command) => { commands[id] = command; } }
    },
    'vscode-languageclient/node': {
      TransportKind: { stdio: 0 },
      LanguageClient: class {
        constructor(id, name, server) { this.server = server; }
        start() { servers.push(this.server); }
      }
    }
  };
  const extension = { exports: {} };
  vm.runInNewContext(code, {
    module: extension, require: name => modules[name],
    process: { platform: process.platform, env: { PATH: process.platform === 'win32' ? `"${toolDir}"` : toolDir } }
  });
  extension.exports.activate({ subscriptions: [], asAbsolutePath: file => path.resolve(file) });
  return { alerts, servers, toolPath, commands, installRuntime() { runtime = 'Microsoft.NETCore.App 10.0.0'; } };
}

test('a missing runtime produces a single runtime alert even with a bundled server', () => {
  for (const runtime of [null, 'Microsoft.NETCore.App 8.0.0']) {
    const { alerts, servers } = activate({ runtime });
    assert.equal(servers.length, 0);
    assert.equal(alerts.length, 1);
    assert.match(alerts[0], /\.NET 10 runtime/);
    assert.doesNotMatch(alerts[0], /tool install/);
  }
});

test('restarting after the runtime is installed recovers without repeating the alert', async () => {
  const host = activate({ runtime: null });
  host.installRuntime();
  await host.commands['heddle.restartServer']();
  assert.equal(host.alerts.length, 1);
  assert.equal(host.servers.length, 1);
});

test('only an absent server suggests the version-pinned tool', () => {
  const { alerts, servers } = activate({ bundled: false });
  assert.equal(servers.length, 0);
  assert.equal(alerts.length, 1);
  assert.match(alerts[0], /dotnet tool install --global Heddle\.LanguageServer --version \d+\.\d+\.\d+/);
});

test('explicit path, bundled DLL and global tool keep their discovery order', () => {
  const custom = activate({ explicit: 'custom-server', runtime: null });
  assert.equal(custom.servers[0].command, 'custom-server');
  const dll = activate({ explicit: 'custom.dll' });
  assert.deepEqual([...dll.servers[0].args], ['exec', 'custom.dll']);
  const packaged = activate({ tool: true });
  assert.deepEqual([...packaged.servers[0].args], ['exec', path.resolve('server/Heddle.LanguageServer.dll')]);
  const global = activate({ bundled: false, tool: true });
  assert.equal(global.servers[0].command, global.toolPath);
  for (const result of [custom, dll, packaged, global]) assert.equal(result.alerts.length, 0);
});
