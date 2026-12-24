import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';

async function eventually(message: string, matches: () => Promise<boolean>): Promise<void> {
  const deadline = Date.now() + 15_000;
  do {
    if (await matches()) return;
    await new Promise(resolve => setTimeout(resolve, 150));
  } while (Date.now() < deadline);
  assert.fail(message);
}

// Called by the VS Code test host in the disposable workspace created by runTest.
export async function run(): Promise<void> {
  const root = vscode.workspace.workspaceFolders![0].uri.fsPath;
  const layout = path.join(root, 'layout.heddle');
  fs.writeFileSync(layout, 'layout');
  fs.mkdirSync(path.join(root, 'sub'));
  const file = path.join(root, 'sub', 'smoke.heddle');
  fs.writeFileSync(file, '@<<{{layout.heddle}}');
  const doc = await vscode.workspace.openTextDocument(file);
  await vscode.window.showTextDocument(doc);
  assert.strictEqual(doc.languageId, 'heddle');
  const ext = vscode.extensions.getExtension('multiarc.heddle');
  assert.ok(ext, 'the extension must be present');
  assert.ok(fs.existsSync(path.join(ext.extensionPath, 'syntaxes/heddle.tmLanguage.json')));
  await eventually('opening a .heddle file must activate the extension', async () => ext.isActive);
  await eventually('the default root must resolve workspace imports', async () => {
    const definitions = await vscode.commands.executeCommand<vscode.Location[]>(
      'vscode.executeDefinitionProvider', doc.uri, new vscode.Position(0, 7));
    return definitions?.some(d => d.uri.toString() === vscode.Uri.file(layout).toString());
  });

  const calls = path.join(root, 'calls.heddle');
  fs.writeFileSync(calls, '@');
  const callDoc = await vscode.workspace.openTextDocument(calls);
  await vscode.window.showTextDocument(callDoc);
  const corpus = path.resolve(__dirname,
    '../../../../src/Heddle.LanguageServices.Tests.Corpus/bin/Debug/net10.0/Heddle.LanguageServices.Tests.Corpus.dll');
  const expectExport = (present: boolean) => eventually('expected badge export present = ' + present, async () => {
    const list = await vscode.commands.executeCommand<vscode.CompletionList>(
      'vscode.executeCompletionItemProvider', callDoc.uri, new vscode.Position(0, 1));
    const labels = list.items.map(item => typeof item.label === 'string' ? item.label : item.label.label);
    return labels.includes('list') && labels.includes('badge') === present;
  });
  const settings = vscode.workspace.getConfiguration('heddle');
  await expectExport(false);
  await settings.update('model.assemblies', [corpus], vscode.ConfigurationTarget.Workspace);
  await expectExport(true);
  await settings.update('model.assemblies', [], vscode.ConfigurationTarget.Workspace);
  await expectExport(false);

  const config = path.join(root, '.heddle-lsp.json');
  fs.writeFileSync(config, JSON.stringify({ assemblies: [corpus] }));
  await expectExport(true);
  fs.writeFileSync(config, JSON.stringify({ assemblies: [] }));
  await expectExport(false);
  fs.writeFileSync(config, JSON.stringify({ assemblies: [corpus] }));
  await expectExport(true);
  fs.unlinkSync(config);
  await expectExport(false);
}
