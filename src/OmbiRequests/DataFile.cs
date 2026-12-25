using System;
using System.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace OmbiRequests
{
    /// <summary>A JSON file in Emby's data folder, written via a temporary file so it is never half written.</summary>
    public sealed class DataFile<T>
        where T : class, new()
    {
        private readonly string path;
        private readonly IJsonSerializer json;
        private readonly ILogger logger;

        public DataFile(string dataPath, string fileName, IJsonSerializer json, ILogger logger)
        {
            path = Path.Combine(dataPath, fileName);
            this.json = json;
            this.logger = logger;
        }

        /// <summary>True if there were files, but none of them could be read.</summary>
        public bool LoadFailed { get; private set; }

        /// <returns>The content, a new object if there is no file or none can be read.</returns>
        public T Load()
        {
            LoadFailed = false;

            // ".tmp" was written completely, but the server stopped before it replaced the file; ".bak" is
            // the content before the last save, for a damaged file.
            foreach (var file in new[] { path, path + ".tmp", path + ".bak" })
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                try
                {
                    var value = json.DeserializeFromFile<T>(file) ?? throw new InvalidDataException("The file is empty.");
                    if (LoadFailed)
                    {
                        logger.Warn("{0} is used instead of the damaged file", file);
                        SetAside();
                    }

                    LoadFailed = false;
                    return value;
                }
                catch (Exception ex)
                {
                    LoadFailed = true;
                    logger.ErrorException("Reading {0} failed", ex, file);
                }
            }

            return new T();
        }

        /// <summary>The next save would make the damaged file the backup and lose the good one.</summary>
        private void SetAside()
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Copy(path, path + ".damaged", true);
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                logger.ErrorException("Setting the damaged file {0} aside failed", ex, path);
            }
        }

        public void Save(T value)
        {
            var tempFile = path + ".tmp";
            try
            {
                json.SerializeToFile(value, tempFile);
                if (File.Exists(path))
                {
                    File.Replace(tempFile, path, path + ".bak");
                }
                else
                {
                    File.Move(tempFile, path);
                }
            }
            catch (Exception ex)
            {
                logger.ErrorException("Saving {0} failed", ex, path);
            }
        }
    }
}
