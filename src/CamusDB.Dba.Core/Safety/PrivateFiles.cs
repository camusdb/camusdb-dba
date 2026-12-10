/**
 * This file is part of CamusDB
 *
 * For the full copyright and license information, please view the LICENSE.txt
 * file that was distributed with this source code.
 */

namespace CamusDB.Dba.Core.Safety;

/// <summary>Files and directories that only the owner can read.</summary>
public static class PrivateFiles
{
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode OwnerDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>A new directory under the system temp directory that only the owner can open.</summary>
    public static DirectoryInfo CreateTempDirectory(string prefix)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory(prefix);

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory.FullName, OwnerDirectory);

        return directory;
    }

    /// <summary>Creates or replaces <paramref name="path"/> with mode 0600 before any byte is written.</summary>
    public static void Write(string path, string content)
    {
        FileStreamOptions options = new() { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };

        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerFile;

        // No byte-order mark: an empty file must stay empty, because SQLite takes an empty file as
        // a new database and three bytes as a damaged one.
        using (StreamWriter writer = new(path, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options))
            writer.Write(content);

        // UnixCreateMode applies only when the file is new; an existing file keeps its old mode.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, OwnerFile);
    }

    /// <summary>Creates <paramref name="directory"/> with mode 0700 when it does not exist yet.</summary>
    public static void EnsureDirectory(string directory)
    {
        if (Directory.Exists(directory))
            return;

        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, OwnerDirectory);
    }

    /// <summary>Removes group and other access from an existing file. Does nothing on Windows.</summary>
    public static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
            return;

        UnixFileMode mode = File.GetUnixFileMode(path);
        UnixFileMode ownerOnly = mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (mode != ownerOnly)
            File.SetUnixFileMode(path, ownerOnly);
    }
}
