using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Linq;
using System.Threading.Tasks;
using OpenRdpGuard.Models;

namespace OpenRdpGuard.Services
{
    public interface ILogService : IDisposable
    {
        Task<List<LoginAttempt>> GetLoginAttemptsAsync(TimeSpan duration);
        string? LastError { get; }
        event Action<LoginAttempt>? LoginAttemptReceived;
        event Action<string>? WatcherError;
        bool IsWatching { get; }
        bool StartWatching(out string? error);
        void StopWatching();
    }

    public class LogService : ILogService
    {
        private const string LoginEventQuery = "*[System[(EventID=4625 or EventID=4624)]]";
        private readonly object _watcherLock = new();
        private EventLogWatcher? _watcher;

        public string? LastError { get; private set; }
        public event Action<LoginAttempt>? LoginAttemptReceived;
        public event Action<string>? WatcherError;

        public bool IsWatching
        {
            get
            {
                lock (_watcherLock)
                {
                    return _watcher != null && _watcher.Enabled;
                }
            }
        }

        public bool StartWatching(out string? error)
        {
            lock (_watcherLock)
            {
                if (_watcher != null && _watcher.Enabled)
                {
                    error = null;
                    return true;
                }

                StopWatchingLocked();

                try
                {
                    var query = new EventLogQuery("Security", PathType.LogName, LoginEventQuery);
                    var watcher = new EventLogWatcher(query);
                    watcher.EventRecordWritten += OnEventRecordWritten;
                    watcher.Enabled = true;

                    _watcher = watcher;
                    LastError = null;
                    error = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    error = ex.Message;
                    System.Diagnostics.Debug.WriteLine($"Error starting log watcher: {ex.Message}");
                    return false;
                }
            }
        }

        public void StopWatching()
        {
            lock (_watcherLock)
            {
                StopWatchingLocked();
            }
        }

        private void StopWatchingLocked()
        {
            if (_watcher == null)
            {
                return;
            }

            try
            {
                _watcher.EventRecordWritten -= OnEventRecordWritten;
                _watcher.Enabled = false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error stopping log watcher: {ex.Message}");
            }
            finally
            {
                try
                {
                    _watcher.Dispose();
                }
                catch
                {
                }

                _watcher = null;
            }
        }

        private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs e)
        {
            if (e.EventException != null)
            {
                LastError = e.EventException.Message;
                System.Diagnostics.Debug.WriteLine($"Log watcher error: {e.EventException.Message}");
                WatcherError?.Invoke(e.EventException.Message);
                return;
            }

            if (e.EventRecord == null)
            {
                return;
            }

            using var record = e.EventRecord;
            var attempt = ParseEvent(record);
            if (attempt != null)
            {
                LoginAttemptReceived?.Invoke(attempt);
            }
        }

        public Task<List<LoginAttempt>> GetLoginAttemptsAsync(TimeSpan duration)
        {
            return Task.Run(() =>
            {
                var results = new List<LoginAttempt>();
                LastError = null;
                try
                {
                    var milliseconds = (long)duration.TotalMilliseconds;
                    var query = $"*[System[(EventID=4625 or EventID=4624) and TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]";
                    var elq = new EventLogQuery("Security", PathType.LogName, query);

                    using (var reader = new EventLogReader(elq))
                    {
                        for (var eventInstance = reader.ReadEvent(); eventInstance != null; eventInstance = reader.ReadEvent())
                        {
                            using (eventInstance)
                            {
                                var attempt = ParseEvent(eventInstance);
                                if (attempt != null)
                                {
                                    results.Add(attempt);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    System.Diagnostics.Debug.WriteLine($"Error reading logs: {ex.Message}");
                }
                return results;
            });
        }

        private LoginAttempt? ParseEvent(EventRecord record)
        {
            try
            {
                var attempt = new LoginAttempt
                {
                    Timestamp = record.TimeCreated ?? DateTime.Now,
                    EventId = record.Id,
                    IsSuccess = record.Id == 4624,
                    RecordId = record.RecordId
                };

                // Parse Properties. Note: Index varies by OS version sometimes, but usually stable.
                // Better to use XML parsing for robustness, but Properties is faster.
                // 4625: IpAddress is usually index 19.
                // 4624: IpAddress is usually index 18.
                // Let's use generic XML parsing for safety.

                var xml = record.ToXml();
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                var data = doc.Descendants().Where(d => d.Name.LocalName == "Data").ToList();

                var ipNode = data.FirstOrDefault(x => x.Attribute("Name")?.Value == "IpAddress");
                var userNode = data.FirstOrDefault(x => x.Attribute("Name")?.Value == "TargetUserName");

                if (ipNode != null) attempt.IpAddress = ipNode.Value;
                if (userNode != null) attempt.Username = userNode.Value;

                // Filter out local/internal IPs if needed, or empty ones (common in 4624 for system services)
                if (string.IsNullOrWhiteSpace(attempt.IpAddress) || attempt.IpAddress == "-") return null;

                return attempt;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            StopWatching();
        }
    }
}
