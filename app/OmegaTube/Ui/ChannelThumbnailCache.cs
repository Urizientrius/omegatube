using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OmegaTube.Data;

namespace OmegaTube.Ui
{
    // Use the same native image path as chapter stills, including its WebP decoder.
    // Only the recent-channel row opts in. Keep at most two native fetches in flight;
    // share pending requests between cards and reuse files across adjacent episodes.
    internal static class ChannelThumbnailCache
    {
        private static readonly SemaphoreSlim slots = new SemaphoreSlim(2);
        private static readonly object gate = new object();
        private static readonly Dictionary<string, Task<string>> pending = new Dictionary<string, Task<string>>();
        private static bool cleaned;

        public static Task<string> Get(string id, string url)
        {
            if (string.IsNullOrEmpty(id) || id.Length != 11) return Task.FromResult<string>(null);
            foreach (char c in id)
            {
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                      c >= '0' && c <= '9' || c == '_' || c == '-'))
                    return Task.FromResult<string>(null);
            }
            string dir = Tizen.Applications.Application.Current.DirectoryInfo.Cache;
            lock (gate)
            {
                if (pending.TryGetValue(id, out Task<string> task)) return task;
                task = Task.Run(() => Fetch(id, url, dir));
                pending[id] = task;
                // Remove only this task; a failed fetch can be retried on another card.
                _ = task.ContinueWith(t =>
                {
                    lock (gate)
                    {
                        if (pending.TryGetValue(id, out Task<string> saved) && saved == t)
                            pending.Remove(id);
                    }
                }, TaskScheduler.Default);
                return task;
            }
        }

        private static async Task<string> Fetch(string id, string url, string dir)
        {
            await slots.WaitAsync().ConfigureAwait(false);
            try
            {
                // Clean old cache files once per app process, away from the UI thread.
                lock (gate)
                {
                    if (!cleaned)
                    {
                        cleaned = true;
                        try
                        {
                            var old = new DirectoryInfo(dir).GetFiles("recent-thumb-*");
                            Array.Sort(old, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                            for (int i = 0; i < old.Length; i++)
                                if (i >= 256 || DateTime.UtcNow - old[i].LastWriteTimeUtc > TimeSpan.FromDays(7))
                                    old[i].Delete();
                        }
                        catch (Exception e) { Tizen.Log.Warn("OmegaTube", "recent thumbnail cleanup: " + e.Message); }
                    }
                }
                string stem = Path.Combine(dir, "recent-thumb-" + id);
                foreach (string ext in new[] { ".jpg", ".png", ".bmp" })
                {
                    string cached = stem + ext;
                    if (ValidImage(cached)) return cached;
                }
                string standard = "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg";
                string alternate = "https://i.ytimg.com/vi/" + id + "/hqdefault.jpg";
                foreach (string source in new[] { string.IsNullOrEmpty(url) ? standard : url, alternate, standard })
                {
                    object res = YouTube.Call(NativeCore.FetchImage(source, stem));
                    string path = Util.Json.Str(res, "path", null);
                    if (ValidImage(path)) return path;
                    Tizen.Log.Warn("OmegaTube", "recent thumbnail " + id + ": " + Util.Json.Str(res, "error", "invalid image"));
                }
            }
            catch (Exception e)
            {
                Tizen.Log.Warn("OmegaTube", "recent thumbnail " + id + ": " + e.Message);
            }
            finally { slots.Release(); }
            return null;
        }

        private static bool ValidImage(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (stream.Length < 64) return false;
                    int a = stream.ReadByte(), b = stream.ReadByte(), c = stream.ReadByte(), d = stream.ReadByte();
                    return (a == 0xff && b == 0xd8 && c == 0xff) ||
                           (a == 0x89 && b == 'P' && c == 'N' && d == 'G') ||
                           (a == 'B' && b == 'M');
                }
            }
            catch { return false; }
        }
    }
}
