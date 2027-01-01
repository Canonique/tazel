// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Driver;
using Canonique.Tazel.Dsl.Build.Prelude;
using Canonique.Tazel.Dsl.Common;
using Canonique.Tazel.Output;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Cli;

/// <summary>The remote part of <c>tazel cache validate --remote</c> and <c>tazel cache repair --remote</c>.</summary>
internal sealed partial class Commands
{
    private async Task<int> CacheCheckAsync(CacheCheckCommand command, CancellationToken cancel)
    {
        var broken = new CacheCommands(reporter, workingDirectory).RunLocal(command.Repair);
        var remoteFailed = command.Remote && !await RemoteCheckAsync(command.Repair, cancel).ConfigureAwait(false);
        if (broken == 0 && !remoteFailed)
        {
            reporter.Success(command.Repair ? "the caches hold nothing broken now" : "nothing in the caches is broken");
        }

        return broken > 0 || remoteFailed ? 1 : 0;
    }

    /// <summary>
    /// Whether the remote cache of MODULE.csx answers and its keys hold: a request for a key no action has, which a
    /// cache that is reached and lets us in answers with 404; for a REAPI cache, its capabilities first (SHA-256, writes,
    /// compression); and the SigningKey, when there is one with a PublicKey, signing what the PublicKey verifies. A
    /// remote executor is asked whether it runs actions with SHA-256 digests. With <paramref name="repair"/>, results of
    /// this machine's valid records that the cache lacks, or holds without a signature the PublicKey takes, are stored
    /// again.
    /// </summary>
    private async Task<bool> RemoteCheckAsync(bool repair, CancellationToken cancel)
    {
        var main = await Workspace.LoadMainModuleAsync(workingDirectory, TazelVersion).ConfigureAwait(false);
        var executorAnswers = main.Globals.execution?.Settings.Remote is not { } executor ||
            await ExecutorCheckAsync(executor, cancel).ConfigureAwait(false);
        if (main.Globals.cache?.Settings.Remote is not { } remote)
        {
            reporter.Plain("remote cache: MODULE.csx sets none");
            return executorAnswers;
        }

        using var cache = Cache.RemoteServices.OpenStore(remote);
        try
        {
            if (cache is Cache.ReapiStore reapi && !CacheCapabilitiesHold(reapi.Client,
                    await reapi.Client.CapabilitiesAsync(cancel).ConfigureAwait(false), remote.Settings.Write))
            {
                return false;
            }

            var probe = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            await cache.GetActionAsync(new Reapi.Digest(probe, 142), cancel).ConfigureAwait(false);
            reporter.Plain($"remote cache: {cache.Host} answers and lets this machine in");
        }
        catch (Exception error) when (error is Cache.RemoteCacheException or Reapi.GrpcException or HttpRequestException or
                                          TaskCanceledException && !cancel.IsCancellationRequested)
        {
            reporter.Error(ErrorCodes.CacheBroken, $"the remote cache at {cache.Host} cannot be used: {error.Message}",
                "check its address, and the Token of Remote.From in MODULE.csx");
            return false;
        }

        if (!KeysMatch(remote.Settings))
        {
            return false;
        }

        return (!repair || await StoreMissingAsync(cache, remote.Settings, cancel).ConfigureAwait(false)) && executorAnswers;
    }

    /// <summary>Says what a REAPI cache offers; false when it cannot serve Tazel, or a writer cannot write to it.</summary>
    private bool CacheCapabilitiesHold(Reapi.ReapiClient client, Reapi.ServerCapabilities capabilities, bool write)
    {
        var api = capabilities.HighApi.Length > 0 ? $"REAPI {capabilities.LowApi} to {capabilities.HighApi}" : "REAPI";
        reporter.Plain($"remote cache: {client.Host} speaks {api}; SHA-256: {(capabilities.CacheTakesSha256 ? "yes" : "no")}; " +
            $"action cache writes: {(capabilities.UpdateEnabled ? "taken" : "refused")}; zstd: " +
            $"{(capabilities.Compressors.Contains(Reapi.ServerCapabilities.Zstd) ? client.Compression ? "offered, used" : "offered, turned off" : "not offered")}; " +
            $"execution: {(capabilities.ExecEnabled ? "enabled" : "disabled")}");
        if (!capabilities.HasCache || !capabilities.CacheTakesSha256)
        {
            reporter.Error(ErrorCodes.CacheBroken, $"the REAPI server at {client.Host} has no cache that takes SHA-256 digests",
                "Tazel digests with SHA-256 only; point Remote.From at a cache that takes it");
            return false;
        }

        if (write && !capabilities.UpdateEnabled)
        {
            reporter.Error(ErrorCodes.CacheBroken, $"Remote.From writes to {client.Host}, which does not let clients write its action cache",
                "set Write = false, or let this client write on the server");
            return false;
        }

        return true;
    }

    /// <summary>Whether the remote executor of MODULE.csx answers and runs actions with SHA-256 digests.</summary>
    private async Task<bool> ExecutorCheckAsync(Dsl.Module.Prelude.Remote executor, CancellationToken cancel)
    {
        try
        {
            using var client = Cache.RemoteServices.OpenReapi(executor);
            var capabilities = await client.CapabilitiesAsync(cancel).ConfigureAwait(false);
            if (capabilities is { HasExecution: true, ExecEnabled: true, ExecutionTakesSha256: true })
            {
                reporter.Plain($"remote executor: {client.Host} runs actions with SHA-256 digests");
                return true;
            }

            reporter.Error(ErrorCodes.CacheBroken, $"the remote executor at {client.Host} does not run actions with SHA-256 digests",
                "point Execution.Remote at a REAPI server whose execution is enabled");
        }
        catch (Exception error) when (error is Reapi.GrpcException or ProjectException)
        {
            reporter.Error(ErrorCodes.CacheBroken, $"the remote executor at {executor.Url} cannot be used: {error.Message}",
                "check its address, and the Token of Execution.Remote in MODULE.csx");
        }

        return false;
    }

    private bool KeysMatch(Dsl.Module.Prelude.RemoteSettings settings)
    {
        var digests = new Digests();
        using var unused = new Cache.RemoteCache(new Uri("http://127.0.0.1/"), null);
        // RemoteActionsOf reads both keys and says which one it cannot.
        RemoteActionsOf(unused, settings, digests);
        var signed = SigningKeysMatch(settings);
        return EncryptionKeysMatch(settings) && signed;
    }

    private bool EncryptionKeysMatch(Dsl.Module.Prelude.RemoteSettings settings)
    {
        var encryptionText = settings.EncryptionKey;
        var (seals, opens) = (!string.IsNullOrEmpty(encryptionText), settings.DecryptionKey.Items.Count > 0);
        if (!seals || !opens)
        {
            reporter.Plain(seals == opens
                ? "remote cache sealing: none; results are stored plain"
                : "remote cache sealing: one key of the pair here; results are sealed or opened, as it says");
            return true;
        }

        var encryptionKey = Cache.CacheEncryptionKey.ParseEncryption(encryptionText!, "the EncryptionKey of the remote cache");
        // Every one is read, so that a broken one is said.
        var decryptionKeys = settings.DecryptionKey.Items.Select(text => Cache.CacheEncryptionKey.ParseDecryption(text, "the DecryptionKey of the remote cache")).ToList();
        var (encapsulation, key) = encryptionKey.Encapsulate("tazel cache validate");
        if (decryptionKeys.Exists(own => own.Decapsulate(encapsulation, "tazel cache validate") is { } opened &&
            CryptographicOperations.FixedTimeEquals(opened, key)))
        {
            reporter.Plain($"remote cache sealing: the DecryptionKey opens what the EncryptionKey seals ({Cache.CacheEncryptionKey.Scheme})");
            return true;
        }

        reporter.Error(ErrorCodes.CacheBroken, "the DecryptionKey of the remote cache does not open what its EncryptionKey seals; " +
            "what this machine writes is not taken by those who hold that DecryptionKey",
            "make a pair with tazel cache keygen --algorithm ml-kem-768 and use both halves");
        return false;
    }

    private bool SigningKeysMatch(Dsl.Module.Prelude.RemoteSettings settings)
    {
        if (settings.PublicKey.Items.Count == 0 || settings.SigningKey is not { Length: > 0 } signingText)
        {
            reporter.Plain(settings.PublicKey.Items.Count > 0
                ? "remote cache keys: a PublicKey; results are taken only with its signature"
                : "remote cache keys: none; results are taken unsigned");
            return true;
        }

        var message = RandomNumberGenerator.GetBytes(64);
        var publicKeys = settings.PublicKey.Items.Select(text => Cache.CacheKey.ParsePublic(text, "the PublicKey of the remote cache")).ToList();
        var signingKey = Cache.CacheKey.ParseSigning(signingText, "the SigningKey of the remote cache");
        var signature = signingKey.Sign(message);
        if (publicKeys.Exists(own => own.Algorithm == signingKey.Algorithm && own.Verify(message, signature)))
        {
            reporter.Plain($"remote cache keys: the SigningKey signs what the PublicKey verifies ({Cache.CacheKey.NameOf(signingKey.Algorithm)})");
            return true;
        }

        reporter.Error(ErrorCodes.CacheBroken, "the SigningKey of the remote cache does not sign what its PublicKey verifies; " +
            "what this machine writes is not taken by those who trust that key", "make a pair with tazel cache keygen and use both halves");
        return false;
    }

    // The valid local results of the module's targets for this machine, stored again where the cache lacks them.
    private async Task<bool> StoreMissingAsync(Cache.IRemoteStore cache, Dsl.Module.Prelude.RemoteSettings settings, CancellationToken cancel)
    {
        if (!settings.Write)
        {
            reporter.Plain("remote cache: Remote.From does not write, so nothing is stored again");
            return true;
        }

        var (options, _) = Dsl.Options.TazelOptionsFile.Effective(workingDirectory);
        var platform = options.Platform ?? Host.Platform;
        var workspace = await Workspace.LoadAsync(workingDirectory, new BuildContext(BuildMode.Debug, platform), TazelVersion,
            reporter.Status, ["//..."]).ConfigureAwait(false);
        var buildOptions = new BuildOptions { Platform = platform, Mode = BuildMode.Debug };
        var planner = new Planner(workspace, buildOptions, new ToolchainChooser(workspace, platform));
        var selector = new Selector(workspace, platform);
        var actions = new HashSet<BuildAction>();
        foreach (var target in Select(selector, ["//..."], BuildKind.Build, platform))
        {
            Collect(planner.Plan(target).Main, actions);
        }

        var digests = new Digests();
        using var store = ActionStore.Open(planner.Layout.Full(ModuleFiles.StateDirectory));
        var local = new ActionCache(digests, store);
        var remote = RemoteActionsOf(cache, settings, digests);
        var stored = 0;
        foreach (var action in actions.Where(local.IsCurrent))
        {
            if (!await remote.HoldsTrustedAsync(action, cancel).ConfigureAwait(false))
            {
                await remote.StoreAsync(action, cancel).ConfigureAwait(false);
                stored++;
            }
        }

        reporter.Plain($"remote cache: stored {stored} result{(stored == 1 ? "" : "s")} of {platform.Name()}, debug, again");
        return true;
    }

    private static void Collect(BuildAction? action, HashSet<BuildAction> into)
    {
        if (action is null || !into.Add(action))
        {
            return;
        }

        foreach (var prerequisite in action.Prerequisites)
        {
            Collect(prerequisite, into);
        }
    }
}
