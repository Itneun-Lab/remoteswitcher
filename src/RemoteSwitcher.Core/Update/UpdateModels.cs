using System;

namespace RemoteSwitcher.Core.Update;

/// <summary>What the app does about a newer release: tell the user, install it when nothing is lost, or not look.</summary>
public enum UpdateMode { Notify, Auto, Off }

/// <summary>A release newer than the running app, with its installer and the checksum published beside it.</summary>
public sealed record UpdateRelease(Version Version, string Tag, string MsiName, Uri MsiUrl, long MsiSize, Uri ChecksumUrl);

/// <summary>A downloaded installer whose SHA-256 matched the published checksum.</summary>
public sealed record UpdatePackage(Version Version, string MsiPath, string Sha256);

/// <summary>What the update helper left behind: the installer's exit code (or -1 to -4) and the version it tried.</summary>
public sealed record UpdateResult(int Code, Version Target);
