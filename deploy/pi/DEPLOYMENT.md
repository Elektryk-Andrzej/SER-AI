# Run SER AI on your Raspberry Pi

This package includes the .NET 8 runtime for 64-bit ARM Linux. It needs no .NET SDK on the Pi. Your AI provider runs the model; the Pi runs Discord and the local SER tools.

## Upload and check

Upload the `.tar.gz` archive and its `.sha256` file. Use the actual archive filename in the commands below.

Stop any running bot before replacing its files. Keep your existing `ser-ai.json`, `data/` and `logs/`.

```sh
cd ~
sha256sum -c raspberry-pi-arm64-ready.tar.gz.sha256
mkdir -p ~/ser-ai
tar -xzf raspberry-pi-arm64-ready.tar.gz -C ~/ser-ai
cd ~/ser-ai
bash check-pi.sh
```

The final line must say `SELF_TEST_PASSED`. This check uses the example configuration, makes no network calls and needs no AI key or Discord token. It loads SER help and search records, checks LabAPI player metadata, and starts separate workers to accept a valid script and reject an invalid one.

Four warnings about LabAPI's server-only YAML converters can appear during knowledge indexing. Those converters are not used by this bot. A successful self-test confirms the player metadata and event catalogues load despite those unrelated converters.

This is the target-machine check. A successful local Windows check does not prove that Unity/Harmony hooks will execute correctly on ARM64.

## Start Discord

Keep your existing configuration. On a fresh installation, copy `ser-ai.example.json` to `ser-ai.json` and enter your credentials.

```sh
chmod 600 ser-ai.json
./SER-AI --config "$HOME/ser-ai/ser-ai.json" discord
```

After the offline check passes, you can also check the online knowledge sources:

```sh
./SER-AI --config "$HOME/ser-ai/ser-ai.json" knowledge --smoke-test
```

That command downloads documentation and may take a while on the first run. Discord mode needs outbound internet access, with no router port forwarding.

## Start after reboot

The included service is configured for `andrzej` and `/home/andrzej/ser-ai`. Adjust those values if you install elsewhere. Stop the manually running bot before starting the service.

```sh
sudo cp ser-ai.service /etc/systemd/system/ser-ai.service
sudo systemctl daemon-reload
sudo systemctl enable --now ser-ai
journalctl -u ser-ai -f
```

## Package contents and rebuilds

`arm64-audit.json` records each managed DLL's architecture, assembly references and SHA-256 hash. Libraries containing unsigned, managed-only x64 IL were re-emitted as AnyCPU for this bot package; APIs and assembly identities were checked before and after. This does not translate native x64 code. Original game-server DLLs outside the published directory are not modified by the packaging tool.

LabAPI 1.1.7, EXILED 9.15.2, the current SER build and YAML dependencies are aligned. The canonical game-assembly filename and fallback copies are included to prevent an older DLL from being loaded from `references/`.

From the repository on Windows, rebuild with PowerShell 7:

```powershell
pwsh -NoProfile -File .\scripts\Publish-RaspberryPi.ps1
```

Use that script for future Pi packages: a plain `dotnet publish` does not make referenced x64 DLLs portable. Each run uses a fresh directory to avoid stale assemblies. Do not deploy these tooling copies as game-server plugins.
