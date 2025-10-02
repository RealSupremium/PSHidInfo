using HidApi;
using System.Diagnostics;

namespace PSHidInfo
{
    /// <summary>
    /// Event arguments for data updates from the device.
    /// </summary>
    public class DataUpdateEventArgs : EventArgs
    {
        public double Median { get; }
        public double Deviation { get; }
        public double Average { get; }

        public DataUpdateEventArgs(double median, double deviation, double average)
        {
            Median = median;
            Deviation = deviation;
            Average = average;
        }
    }
    
    public class RateEventArgs : EventArgs
    {
        public Rate PollRate { get; }

        public RateEventArgs(Rate pollRate)
        {
            PollRate = pollRate;
        }
    }

    /// <summary>
    /// Manages the reading and writing threads for a specific PS HID device.
    /// Implements IDisposable to ensure proper resource cleanup.
    /// </summary>
    public class PSHidDevice : IDisposable
    {
        private readonly Device _device;
        private readonly ushort _productId;
        private readonly CancellationTokenSource _cancellationTokenSource;

        // Rolling statistics for frequency
        private readonly RollingAverage _rollingAverage = new RollingAverage(200);
        private readonly RollingMedian _rollingMedian = new RollingMedian(200);

        // Rolling statistics for latency
        private readonly RollingAverage _rollingAverageLatency = new RollingAverage(20);
        private readonly RollingMedian _rollingMedianLatency = new RollingMedian(20);

        /// <summary>
        /// Fires when new frequency data is available.
        /// </summary>
        public event EventHandler<DataUpdateEventArgs>? FrequencyDataUpdated;

        /// <summary>
        /// Fires when new latency data is available.
        /// </summary>
        public event EventHandler<DataUpdateEventArgs>? LatencyDataUpdated;

        /// <summary>
        /// Fires when new poll rate data is available.
        /// </summary>
        public event EventHandler<RateEventArgs>? RateUpdated;

        /// <summary>
        /// Initializes a new instance of the PSHidDevice class.
        /// </summary>
        /// <param name="device">The HID device to manage.</param>
        public PSHidDevice(Device device, ushort productId)
        {
            _device = device;
            _productId = productId;
            _cancellationTokenSource = new CancellationTokenSource();
        }

        public async Task Start()
        {
            try
            {
                var token = _cancellationTokenSource.Token;
                Task ReadThreadTask = Task.Run(() => ReadThread(token), token);
                Task WriteThreadTask = WriteThread(token);

                Task firstTask = await Task.WhenAny(ReadThreadTask, WriteThreadTask);

                if (firstTask.IsFaulted)
                {
                    throw firstTask.Exception.GetBaseException() ?? new Exception("An error occurred in the device threads.");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Device error: {ex.Message}");
                throw; // Rethrow to be handled by the UI
            }
        }

        private void ReadThread(CancellationToken token)
        {
            // In my tests, the max input report length is 78, but we'll use a slightly larger buffer just in case.
            byte[] reportBuffer = new byte[128];

            uint? lastDeviceTimeNullable = null;

            // This is a bit of a hack. Might also want to support other PS controllers in the future?
            bool isDualsense = _productId == 3302 || _productId == 3570;

            int deviceTimestampOffset = isDualsense ? 50 : 49;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    int readLength = _device.Read(reportBuffer);

                    for (int i = 0; i < readLength / 78; i++)
                    {
                        uint currentTime = (uint)BitConverter.ToInt32(reportBuffer, deviceTimestampOffset + (i * 78));

                        if (lastDeviceTimeNullable is uint lastDeviceTime && currentTime != lastDeviceTime)
                        {
                            uint delta = currentTime - lastDeviceTime;

                            double frequency = 3e6 / (double)delta;
                            _rollingAverage.Add(frequency);
                            _rollingMedian.Add(_rollingAverage.Average);

                            OnFrequencyDataUpdated(new DataUpdateEventArgs(_rollingMedian.Median, _rollingMedian.Deviation, _rollingAverage.Average));
                        }

                        lastDeviceTimeNullable = currentTime;
                    }
                }
                catch (IOException) { break; } // Stream was likely closed
                catch (TimeoutException) { continue; } // No data, continue waiting
                catch (Exception) { break; } // Other exceptions
            }
        }

        /// <summary>
        /// The main loop for getting latency from the HID device.
        /// </summary>
        private async Task WriteThread(CancellationToken token)
        {
            Stopwatch stopwatch = new Stopwatch();
            byte[] featureReport = new byte[0x40];

            while (!token.IsCancellationRequested)
            {
                try
                {
                    // GetFeature will block until the device responds.
                    // We'll also measure the time it takes.
                    await Task.Run(() =>
                    {
                        featureReport.AsSpan().Fill(0);

                        featureReport[0] = 0x80; // Report ID
                        featureReport[1] = 0x09;
                        featureReport[2] = 0x1a;

                        var crc = CRC32.CalculateCrc32(0x53, featureReport);
                        BitConverter.GetBytes(crc).CopyTo(featureReport, featureReport.Length - 4);

                        _device.SendFeatureReport(featureReport);

                        stopwatch.Restart();
                        var featureReportResult = _device.GetFeatureReport(0x81, 0x40);
                        stopwatch.Stop();

                        if (featureReportResult[1] == 0x09 && featureReportResult[2] == 0x1a)
                        {
                            OnRateUpdated(new RateEventArgs((Rate)featureReportResult[4]));
                        }
                    }, token);

                    // Calculate and report latency stats
                    _rollingAverageLatency.Add(stopwatch.Elapsed.TotalMilliseconds);
                    _rollingMedianLatency.Add(stopwatch.Elapsed.TotalMilliseconds);

                    OnLatencyDataUpdated(new DataUpdateEventArgs(_rollingMedianLatency.Median, _rollingMedianLatency.Deviation, _rollingAverageLatency.Average));

                    // Wait before the next latency check
                    await Task.Delay(TimeSpan.FromMilliseconds(100), token);
                }
                catch (OperationCanceledException)
                {
                    break; // Exit if cancellation is requested
                }
            }
        }

        /// <summary>
        /// Sets the output polling rate of the device.
        /// </summary>
        public void SetPollingRate(Rate newRate)
        {
            byte[] featureReport = new byte[0x30];
            featureReport.AsSpan().Fill(0);

            featureReport[0] = 0x08; // Report ID
            featureReport[1] = 0x0E;

            // First, send a zero rate to reset
            int rate = 0;
            BitConverter.GetBytes(rate).CopyTo(featureReport, 2);
            uint crc = CRC32.CalculateCrc32(0x53, featureReport);
            BitConverter.GetBytes(crc).CopyTo(featureReport, 0x2C);
            _device.SendFeatureReport(featureReport);

            // Then, send the new rate
            rate = (int)newRate + (((int)newRate / 6) << 16);
            BitConverter.GetBytes(rate).CopyTo(featureReport, 2);
            crc = CRC32.CalculateCrc32(0x53, featureReport);
            BitConverter.GetBytes(crc).CopyTo(featureReport, 0x2C);
            _device.SendFeatureReport(featureReport);

            // Reset statistics after changing the rate
            _rollingAverage.Reset();
            _rollingMedian.Reset();
            _rollingAverageLatency.Reset();
            _rollingMedianLatency.Reset();
        }

        protected virtual void OnFrequencyDataUpdated(DataUpdateEventArgs e)
        {
            FrequencyDataUpdated?.Invoke(this, e);
        }

        protected virtual void OnLatencyDataUpdated(DataUpdateEventArgs e)
        {
            LatencyDataUpdated?.Invoke(this, e);
        }

        protected virtual void OnRateUpdated(RateEventArgs e)
        {
            RateUpdated?.Invoke(this, e);
        }

        /// <summary>
        /// Disposes of the device's resources, stopping threads and closing the stream.
        /// </summary>
        public void Dispose()
        {
            _cancellationTokenSource.Cancel();
            _device?.Dispose();
            _cancellationTokenSource.Dispose();
            Hid.Exit();
            GC.SuppressFinalize(this);
        }
    }
}
