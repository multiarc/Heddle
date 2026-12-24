import * as fs from 'fs';
import * as path from 'path';
import { execFileSync } from 'node:child_process';
import { downloadAndUnzipVSCode, runTests } from '@vscode/test-electron';

async function main(): Promise<void> {
  // CI passes the extension/ directory extracted from the VSIX. A plain npm test
  // builds from source and runs against the local Debug server.
  const packaged = process.argv[2];
  const extensionDevelopmentPath = packaged ? path.resolve(packaged) : path.resolve(__dirname, '../..');
  const temp = fs.mkdtempSync(path.join(__dirname, 'test-'));
  const workspace = path.join(temp, 'workspace');
  try {
    fs.mkdirSync(workspace);
    if (!packaged) {
      fs.mkdirSync(path.join(workspace, '.vscode'));
      fs.writeFileSync(path.join(workspace, '.vscode/settings.json'), JSON.stringify({
        'heddle.server.path': path.resolve(extensionDevelopmentPath,
          '../../src/Heddle.LanguageServer/bin/Debug/net10.0/Heddle.LanguageServer.dll')
      }));
    }
    const extensionTestsPath = path.join(__dirname, 'smoke.test.js');
    const vscodeExecutablePath = process.env.VSCODE_EXECUTABLE_PATH;
    const launchArgs = [workspace, '--disable-extensions', '--disable-telemetry'];
    if (process.platform === 'win32') {
      // test-electron 2.5 runs the Windows executable through a shell. Pass
      // each path directly to Code, including spaces in the workspace or VSIX path.
      const executable = vscodeExecutablePath || await downloadAndUnzipVSCode();
      const env = { ...process.env };
      delete env.ELECTRON_RUN_AS_NODE;
      execFileSync(executable, [
        ...launchArgs, '--disable-updates', '--skip-welcome', '--skip-release-notes',
        '--disable-workspace-trust',
        '--user-data-dir=' + path.join(temp, 'profile'),
        '--extensions-dir=' + path.join(temp, 'extensions'),
        '--extensionTestsPath=' + extensionTestsPath,
        '--extensionDevelopmentPath=' + extensionDevelopmentPath
      ], { env, stdio: 'inherit', windowsHide: true });
    } else {
      await runTests({
        extensionDevelopmentPath, extensionTestsPath, vscodeExecutablePath, launchArgs,
        extensionTestsEnv: { ELECTRON_RUN_AS_NODE: undefined }
      });
    }
  } finally {
    fs.rmSync(temp, { recursive: true, force: true, maxRetries: 5 });
  }
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
