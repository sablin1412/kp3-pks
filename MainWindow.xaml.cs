using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HttpMonitorApp
{
    public partial class MainWindow : Window
    {
        // === СЕРВЕРНЫЕ ПЕРЕМЕННЫЕ ===
        private HttpListener _listener;
        private bool _isRunning = false;
        private DateTime _startTime;
        private int _getRequests = 0;
        private int _postRequests = 0;
        private long _totalProcessingTimeMs = 0;
        private readonly object _statsLock = new object(); // Для потокобезопасности
        private readonly object _fileLock = new object();  // Для записи в файл
        
        // Коллекция логов (автоматически обновляет DataGrid)
        private ObservableCollection<LogEntry> _logs = new ObservableCollection<LogEntry>();
        private List<string> _savedMessages = new List<string>();

        // === КЛИЕНТСКИЕ ПЕРЕМЕННЫЕ ===
        private static readonly HttpClient _httpClient = new HttpClient();

        public MainWindow()
        {
            InitializeComponent();
            LogsDataGrid.ItemsSource = _logs;
            
            // Запускаем таймер для обновления аптайма на экране
            System.Windows.Threading.DispatcherTimer timer = new System.Windows.Threading.DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (s, e) => UpdateStatsUI();
            timer.Start();
        }

        // ==========================================
        // 1. HTTP СЕРВЕР И МОНИТОРИНГ
        // ==========================================
        private async void StartServer_Click(object sender, RoutedEventArgs e)
        {
            string port = PortTextBox.Text.Trim();
            if (!int.TryParse(port, out _))
            {
                MessageBox.Show("Введите корректный номер порта!");
                return;
            }

            try
            {
                _listener = new HttpListener();
                // Слушаем все запросы на указанном порту
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();

                _isRunning = true;
                _startTime = DateTime.Now;

                // Обновляем UI
                StartServerBtn.IsEnabled = false;
                StopServerBtn.IsEnabled = true;
                PortTextBox.IsEnabled = false;
                ServerStatusText.Text = "Статус: Работает";
                ServerStatusText.Foreground = Brushes.Green;

                // Запускаем асинхронный цикл прослушивания
                await ListenAsync();
            }
            catch (HttpListenerException ex)
            {
                MessageBox.Show($"Ошибка запуска сервера: {ex.Message}\n\nВозможно, порт занят или нужны права Администратора.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void StopServer_Click(object sender, RoutedEventArgs e)
        {
            _isRunning = false;
            _listener?.Stop();
            _listener?.Close();

            // Обновляем UI
            StartServerBtn.IsEnabled = true;
            StopServerBtn.IsEnabled = false;
            PortTextBox.IsEnabled = true;
            ServerStatusText.Text = "Статус: Остановлен";
            ServerStatusText.Foreground = Brushes.Red;
        }

        private async Task ListenAsync()
        {
            while (_isRunning)
            {
                try
                {
                    // Ждем входящий запрос
                    HttpListenerContext context = await _listener.GetContextAsync();
                    
                    // Многопоточная обработка: передаем запрос в отдельный поток
                    _ = Task.Run(() => ProcessRequest(context));
                }
                catch (HttpListenerException)
                {
                    // Игнорируем ошибку при остановке сервера
                }
            }
        }

        private async Task ProcessRequest(HttpListenerContext context)
        {
            Stopwatch sw = Stopwatch.StartNew();
            var request = context.Request;
            var response = context.Response;

            string method = request.HttpMethod;
            string url = request.Url.ToString();
            int statusCode = 200;
            string responseString = "";

            try
            {
                // Маршрутизация запросов
                if (method == "GET")
                {
                    lock (_statsLock) _getRequests++;
                    
                    // Собираем статистику для ответа
                    var stats = new
                    {
                        Uptime = (DateTime.Now - _startTime).ToString(@"hh\:mm\:ss"),
                        GetRequests = _getRequests,
                        PostRequests = _postRequests,
                        MessagesSaved = _savedMessages.Count
                    };
                    responseString = JsonSerializer.Serialize(stats);
                    response.ContentType = "application/json";
                }
                else if (method == "POST")
                {
                    lock (_statsLock) _postRequests++;

                    // Читаем JSON из тела запроса
                    using (StreamReader reader = new StreamReader(request.InputStream, request.ContentEncoding))
                    {
                        string requestBody = await reader.ReadToEndAsync();
                        
                        try
                        {
                            var jsonDoc = JsonDocument.Parse(requestBody);
                            string msg = jsonDoc.RootElement.GetProperty("message").GetString();
                            
                            lock (_statsLock)
                            {
                                _savedMessages.Add(msg);
                            }
                            
                            string uniqueId = Guid.NewGuid().ToString();
                            responseString = JsonSerializer.Serialize(new { Status = "Success", Id = uniqueId, SavedMessage = msg });
                        }
                        catch
                        {
                            statusCode = 400; // Bad Request
                            responseString = JsonSerializer.Serialize(new { Error = "Неверный формат JSON. Ожидается {\"message\": \"текст\"}" });
                        }
                    }
                    response.ContentType = "application/json";
                }
                else
                {
                    statusCode = 405; // Method Not Allowed
                    responseString = "Method Not Allowed";
                }
            }
            catch (Exception ex)
            {
                statusCode = 500;
                responseString = $"Internal Server Error: {ex.Message}";
            }
            finally
            {
                // Отправляем ответ клиенту
                byte[] buffer = Encoding.UTF8.GetBytes(responseString);
                response.StatusCode = statusCode;
                response.ContentLength64 = buffer.Length;
                
                try 
                {
                    await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
                    response.OutputStream.Close();
                } 
                catch { /* Игнорируем ошибки обрыва соединения клиентом */ }

                sw.Stop();
                long elapsed = sw.ElapsedMilliseconds;

                lock (_statsLock)
                {
                    _totalProcessingTimeMs += elapsed;
                }

                // Запись логов и обновление UI (выполняем в UI-потоке)
                var logEntry = new LogEntry
                {
                    Timestamp = DateTime.Now,
                    Method = method,
                    Url = url,
                    StatusCode = statusCode,
                    ProcessingTimeMs = elapsed
                };

                Application.Current.Dispatcher.Invoke(() =>
                {
                    _logs.Add(logEntry);
                    ApplyFilters();
                    UpdateChart();
                });

                // Логирование в файл
                SaveLogToFile(logEntry, request.Headers.ToString());
            }
        }

        private void SaveLogToFile(LogEntry log, string headers)
        {
            // Потокобезопасная запись в файл
            lock (_fileLock)
            {
                string logText = $"[{log.Timestamp:yyyy-MM-dd HH:mm:ss}] {log.Method} {log.Url} | Status: {log.StatusCode} | Time: {log.ProcessingTimeMs}ms\nHeaders:\n{headers}\n---------------------------\n";
                File.AppendAllText("logs.txt", logText);
            }
        }

        // ==========================================
        // 2. ОБНОВЛЕНИЕ UI И АНАЛИТИКА
        // ==========================================
        private void UpdateStatsUI()
        {
            if (!_isRunning) return;

            lock (_statsLock)
            {
                int totalReqs = _getRequests + _postRequests;
                long avgTime = totalReqs > 0 ? _totalProcessingTimeMs / totalReqs : 0;
                string uptime = (DateTime.Now - _startTime).ToString(@"hh\:mm\:ss");

                StatsTextBlock.Text = $"GET: {_getRequests} | POST: {_postRequests} | Среднее время: {avgTime} мс | Аптайм: {uptime}";
            }
        }

        private void Filter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            ApplyFilters();
        }

        private void ApplyFilters()
        {
            var filtered = _logs.AsEnumerable();

            // Фильтр по методу
            if (MethodFilterCombo.SelectedItem is ComboBoxItem methodItem && methodItem.Content.ToString() != "Все")
            {
                filtered = filtered.Where(l => l.Method == methodItem.Content.ToString());
            }

            // Фильтр по статусу
            if (StatusFilterCombo.SelectedItem is ComboBoxItem statusItem && statusItem.Content.ToString() != "Все")
            {
                int status = int.Parse(statusItem.Content.ToString());
                filtered = filtered.Where(l => l.StatusCode == status);
            }

            // Чтобы не терять виртуализацию и биндинги, просто переназначаем ItemsSource
            LogsDataGrid.ItemsSource = new ObservableCollection<LogEntry>(filtered);
        }

        private void UpdateChart()
        {
            // Группируем логи по минутам для графика пиковой нагрузки
            var groupedLogs = _logs
                .GroupBy(l => l.Timestamp.ToString("HH:mm"))
                .Select(g => new ChartBar { Label = g.Key, Count = g.Count() })
                .TakeLast(10) // Берем последние 10 минут
                .ToList();

            if (!groupedLogs.Any()) return;

            int maxCount = groupedLogs.Max(g => g.Count);
            
            // Масштабируем высоту столбиков (максимальная высота 80 пикселей)
            foreach (var bar in groupedLogs)
            {
                bar.Height = maxCount > 0 ? (double)bar.Count / maxCount * 80 : 0;
                if (bar.Height < 5) bar.Height = 5; // Минимальная высота, чтобы было видно
            }

            ChartItemsControl.ItemsSource = groupedLogs;
        }

        // ==========================================
        // 3. HTTP КЛИЕНТ
        // ==========================================
        private void ClientMethodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            
            // Включаем поле для тела запроса только если выбран POST
            if (ClientMethodCombo.SelectedItem is ComboBoxItem item && item.Content.ToString() == "POST")
            {
                ClientBodyTextBox.IsEnabled = true;
            }
            else
            {
                ClientBodyTextBox.IsEnabled = false;
            }
        }

        private async void SendRequest_Click(object sender, RoutedEventArgs e)
        {
            string url = ClientUrlTextBox.Text.Trim();
            string method = (ClientMethodCombo.SelectedItem as ComboBoxItem)?.Content.ToString();
            
            ClientResponseTextBox.Text = "Отправка запроса...";

            try
            {
                HttpResponseMessage response;
                
                if (method == "GET")
                {
                    response = await _httpClient.GetAsync(url);
                }
                else // POST
                {
                    string jsonBody = ClientBodyTextBox.Text;
                    var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    response = await _httpClient.PostAsync(url, content);
                }

                string responseString = await response.Content.ReadAsStringAsync();
                
                // Красиво форматируем вывод
                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"Статус: {(int)response.StatusCode} {response.StatusCode}");
                sb.AppendLine("Заголовки:");
                foreach (var header in response.Headers)
                {
                    sb.AppendLine($"  {header.Key}: {string.Join(", ", header.Value)}");
                }
                sb.AppendLine("\nТело ответа:");
                
                // Пытаемся красиво отформатировать JSON (если это он)
                try
                {
                    var parsedJson = JsonSerializer.Deserialize<object>(responseString);
                    sb.AppendLine(JsonSerializer.Serialize(parsedJson, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch
                {
                    sb.AppendLine(responseString); // Если не JSON, выводим как есть
                }

                ClientResponseTextBox.Text = sb.ToString();
            }
            catch (Exception ex)
            {
                ClientResponseTextBox.Text = $"Ошибка при отправке запроса:\n{ex.Message}";
            }
        }
    }

    // Вспомогательные классы для данных
    public class LogEntry
    {
        public DateTime Timestamp { get; set; }
        public string Method { get; set; }
        public string Url { get; set; }
        public int StatusCode { get; set; }
        public long ProcessingTimeMs { get; set; }
    }

    public class ChartBar
    {
        public string Label { get; set; }
        public int Count { get; set; }
        public double Height { get; set; }
    }
}