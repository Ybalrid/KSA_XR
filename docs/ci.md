# Main preview builds

The [Main preview workflow](../.github/workflows/main-preview.yml) checks on pushes to `main`, every day at 04:17 UTC, and on manual runs from `main`. The nightly run picks up assembly updates when the mod source stays the same. If both commits already match the published preview, the run skips compilation and publishing.

The workflow checks out the latest `main` commit from `Ybalrid/ksa-private-assemblies`. It expects the DLLs and `VERSION.txt` at the repository root. Tag each assembly snapshot with the build number in `VERSION.txt` and push the branch and tag together. CI checks that the tag points to the checked-out commit and that the number matches the fourth component of `KSA.dll`'s assembly version.

GitHub Actions builds Windows x64 Release with .NET 10. The ZIP has one top-level directory, `KSA_XR/`. It contains `mod.toml`, the mod DLL, its bundled dependencies and a `BUILD.txt` with the full KSA version and both source commits. StarMap supplies Harmony, and the game supplies its own assemblies.

The [rolling prerelease](https://github.com/Ybalrid/KSA_XR/releases/tag/main-preview) is marked as an untested preview. When either commit changes, the workflow uploads the new ZIP to a draft, refreshes the annotated tag, then replaces the previous release at the same URL with a fresh publication date. A retry can reuse the staged ZIP if publication fails. The Actions copy of the ZIP expires after three days. [GitHub release settings](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

## Harmony compatibility check

Before packaging, the workflow loads the Release mod DLL alongside the same KSA assemblies used to compile it and runs the mod's patch installer. Required patch failures stop the build before publishing. The Actions summary reports each optional renderer patch group, and its installation errors appear in the run log. The check stops after patch installation. Live rendering and headset behavior require an in-game test.

When compilation or a Harmony check fails against a verified KSA build, the workflow opens **Main branch not compatible with KSA build X at commit SHA** and assigns it to the repository owner. The title uses the full mod commit SHA. A matching issue for the same build and commit counts even if it is closed. Before creating an issue, the workflow checks that the tested commit is still the head of `main`. The issue includes the KSA version, both commits, the failed patch groups when available, and a link to the Actions run. It uses the built-in Actions token with `issues: write` on the reporting job. [GitHub assignment notifications](https://docs.github.com/en/subscriptions-and-notifications/concepts/about-notifications#default-subscriptions)

If only optional patch groups fail, the workflow records the issue before publishing the untested preview. Package restoration, assembly verification, and publishing errors are tracked in the Actions run.

To run it locally after a Release x64 build, pass the mod output and the KSA assembly directory used for that build.

```powershell
dotnet run --file .github/scripts/CheckHarmony.cs -- bin/x64/Release/net10.0-windows 'C:\Program Files\Kitten Space Agency'
```

## Set up the assembly checkout

1. Generate a dedicated key in PowerShell. Press Enter twice at the passphrase prompts so the runner can use the key unattended.

   ```powershell
   $ksaCiKey = Join-Path $env:USERPROFILE '.ssh\ksa_xr_assemblies_ci'
   New-Item -ItemType Directory -Force -Path (Split-Path $ksaCiKey) | Out-Null
   ssh-keygen -t ed25519 -C 'KSA_XR GitHub Actions' -f $ksaCiKey
   ```

2. In **ksa-private-assemblies → Settings → Deploy keys → Add deploy key**, paste the contents of `ksa_xr_assemblies_ci.pub`. Use a title such as `KSA_XR Actions` and leave **Allow write access** unchecked. [Deploy key settings](https://github.com/Ybalrid/ksa-private-assemblies/settings/keys) · [GitHub deploy key guide](https://docs.github.com/en/authentication/connecting-to-github-with-ssh/managing-deploy-keys#deploy-keys)

   ```powershell
   Get-Content -LiteralPath "$ksaCiKey.pub" -Raw | Set-Clipboard
   ```

3. In **KSA_XR → Settings → Secrets and variables → Actions → New repository secret**, name it `KSA_ASSEMBLIES_DEPLOY_KEY`. Paste the entire `ksa_xr_assemblies_ci` private key, including its BEGIN and END lines. [Actions secret settings](https://github.com/Ybalrid/KSA_XR/settings/secrets/actions) · [GitHub Actions secret guide](https://docs.github.com/en/actions/how-tos/write-workflows/choose-what-workflows-do/use-secrets#creating-secrets-for-a-repository)

   ```powershell
   Get-Content -LiteralPath $ksaCiKey -Raw | Set-Clipboard
   ```

4. Once the workflow is on `main`, open **Actions → Main preview → Run workflow** and select `main`. The first run should show the checked KSA version, a ZIP under **Artifacts**, and a prerelease under **Releases**. Publishing uses GitHub Actions' built-in token with `contents: write` on the publish job. [Main preview runs](https://github.com/Ybalrid/KSA_XR/actions/workflows/main-preview.yml)
