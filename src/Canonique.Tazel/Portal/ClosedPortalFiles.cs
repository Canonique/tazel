// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Canonique.Tazel.Dsl.Registries;
using Canonique.Tazel.Project;

namespace Canonique.Tazel.Portal;

/// <summary>
/// Tazel Portal Registry while it is not open yet: it has nothing and cannot be asked. To say so is an error and no absence, as
/// for every registry that cannot be reached.
/// </summary>
internal sealed class ClosedPortalFiles : IRegistryFiles
{
    private static readonly string Instead = $"take it from a registry of {TazelRegistriesFile.FileName}, or as a LocalModule";

    /// <summary>Nothing is asked over a network, so a command that is offline gets the same answer.</summary>
    public bool AreLocal => true;

    /// <summary>What to say when <paramref name="module"/> could come from the portal alone.</summary>
    /// <param name="module">The module.</param>
    /// <param name="others">The registries that were asked and do not have it; empty for none.</param>
    public static string Says(string module, string others) => others.Length == 0
        ? $"{module} would come from Tazel Portal Registry, which is not open yet; {Instead}"
        : $"{module} is not in {others}, and Tazel Portal Registry is not open yet; {Instead}";

    public string Show(string path) => new Uri(TazelRegistriesFile.PortalRegistryUri, path).ToString();

    public Task<RegistryAnswer> ReadAsync(string path, string? etag, CancellationToken cancel) => throw Closed(path);

    public Task CopyAsync(string path, string destination, long size, CancellationToken cancel) => throw Closed(path);

    // A path begins with the group and the name of the module.
    private static ProjectException Closed(string path) => new(Says(string.Join(':', path.Split('/')[..2]), ""));
}
