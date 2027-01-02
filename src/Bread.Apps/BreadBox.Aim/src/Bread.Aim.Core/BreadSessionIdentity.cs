namespace Bread.Aim.Core;

/// <summary>
///     Identity presented to Bread for one BreadBox Aim process/session. The client id is
///     randomized per session so Bread can treat approval as scoped to this process only.
/// </summary>
public sealed record BreadSessionIdentity(string ClientId, string ClientName);
