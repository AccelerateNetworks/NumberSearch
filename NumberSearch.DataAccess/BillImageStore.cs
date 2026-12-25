namespace NumberSearch.DataAccess
{
    /// <summary>
    /// A reason why a bill could not be saved. The message is written for customers.
    /// </summary>
    public class BillImageException(string message) : Exception(message)
    {
    }

    /// <summary>
    /// Keeps the phone bills that customers upload in a private folder on the app server, as {root}/{order id}/{file name}.
    /// Mvc writes them and Ops reads them, so both must run on the same server and use the same folder.
    /// </summary>
    public class BillImageStore
    {
        public const string DefaultRoot = "/var/lib/numbersearch/bills";

        // Kestrel refuses requests over 30,000,000 bytes, so the limit has to stay below that to give a readable message.
        public const long MaxBytes = 25 * 1024 * 1024;

        // Uploads are public and land on the disk that everything else on the server uses. Never fill it.
        private const long MinimumFreeBytes = 1024L * 1024 * 1024;

        private readonly string _root;

        /// <param name="root">The ConnectionStrings:BillImagePath setting. Blank means the default folder.</param>
        public BillImageStore(string? root)
        {
            var path = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root.Trim();

            if (!Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("The bill image folder has to be a full path.", nameof(root));
            }

            _root = Path.GetFullPath(path);
        }

        /// <summary>
        /// Saves an upload under a new random name and returns that name. Only the extension of the customer's file name is kept.
        /// </summary>
        public async Task<string> SaveAsync(Guid orderId, string? originalName, Stream content, CancellationToken cancellationToken = default)
        {
            if (orderId == Guid.Empty)
            {
                throw new BillImageException("We couldn't find the order this bill belongs to.");
            }

            var folder = OrderFolder(orderId);
            CreatePrivateFolder(_root);
            CreatePrivateFolder(folder);

            if (new DriveInfo(_root).AvailableFreeSpace < MinimumFreeBytes)
            {
                throw new IOException("Less than 1 GB is free on the disk that holds the bill images.");
            }

            var fileName = $"{Guid.NewGuid()}{SafeExtension(originalName)}";
            // Names that start with a dot can't be read back, so a half written file is never served.
            var temporary = Path.Combine(folder, $".{Guid.NewGuid()}.tmp");

            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                await using (var file = new FileStream(temporary, options))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxBytes)
                        {
                            throw new BillImageException($"The file is larger than {MaxBytes / 1024 / 1024} MB.");
                        }
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, Path.Combine(folder, fileName), overwrite: false);
            }
            catch
            {
                File.Delete(temporary);
                throw;
            }

            return fileName;
        }

        /// <summary>
        /// Opens a saved bill. Returns null when the order id or the file name isn't valid, or when there is no such file.
        /// </summary>
        public FileStream? OpenRead(string? orderId, string? fileName)
        {
            if (!Guid.TryParse(orderId, out var id) || !IsSafeName(fileName))
            {
                return null;
            }

            var path = Path.Combine(OrderFolder(id), fileName!);

            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }

        /// <summary>
        /// True for a plain file name. Older bills have names with spaces, so only what could leave the folder is refused.
        /// </summary>
        public static bool IsSafeName(string? fileName)
        {
            return !string.IsNullOrWhiteSpace(fileName)
                && fileName.Length <= 255
                && !fileName.StartsWith('.')
                && !fileName.Any(x => x is '/' or '\\' or ':' || char.IsControl(x));
        }

        private string OrderFolder(Guid orderId) => Path.Combine(_root, orderId.ToString());

        private static string SafeExtension(string? originalName)
        {
            var extension = Path.GetExtension(originalName) ?? string.Empty;
            return extension.Length is > 1 and <= 11 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : string.Empty;
        }

        private static void CreatePrivateFolder(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }
}
