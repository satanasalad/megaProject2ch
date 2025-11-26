using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ChatServer
{
    class Program
    {
        // Класс с информацией о клиенте
        class ClientInfo
        {
            public TcpClient TcpClient;               // TCP-соединение клиента
            public string Username;                   // логин пользователя
            public string Room;                       // текущая комната
            public string PrivateWith;                // приватный чат — имя собеседника
            public bool WaitingPrivateRequest;        // ожидаем ли ответа на приватный запрос
            public string PendingPrivateRequestFrom;  // кто прислал запрос
            public string PendingPrivateRequestTo;    // кому отправлен запрос
            public int WarnCount = 0;                 // количество предупреждений
            public bool IsBanned = false;             // бан
        }

        // список клиентов по логину
        static Dictionary<string, ClientInfo> clients = new Dictionary<string, ClientInfo>(StringComparer.OrdinalIgnoreCase);

        // список комнат: название → описание
        static Dictionary<string, string> rooms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // запрещённые слова
        static HashSet<string> bannedWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static object locker = new object();

        static void Main(string[] args)
        {
            // создаём стартовую комнату general
            rooms["general"] = "Default general room";

            TcpListener server = new TcpListener(IPAddress.Any, 5050);
            server.Start();
            Console.WriteLine("Server started on port 5050...");

            // поток админ-панели
            Thread adminThread = new Thread(AdminPanel);
            adminThread.IsBackground = true;
            adminThread.Start();

            // бесконечно принимаем новые подключения
            while (true)
            {
                TcpClient tcp = server.AcceptTcpClient();
                Thread t = new Thread(HandleClient);
                t.Start(tcp);
            }
        }

        // Админ-панель: создание комнат, удаление, бан слов, список и т.д.
        static void AdminPanel()
        {
            Console.WriteLine("Admin panel started. Commands:");
            Console.WriteLine("  /create <roomName> <description>   - create room with description");
            Console.WriteLine("  /delete <roomName>                - delete room (users moved to /general)");
            Console.WriteLine("  /ban <word>                       - add banned word");
            Console.WriteLine("  /unban <word>                     - remove banned word");
            Console.WriteLine("  /banwords                          - list banned words");
            Console.WriteLine("  /rooms                             - list rooms");

            while (true)
            {
                string line = Console.ReadLine();
                if (string.IsNullOrEmpty(line)) continue;

                // команда создания комнаты
                if (line.StartsWith("/create "))
                {
                    string rest = line.Substring(7).Trim();
                    int idx = rest.IndexOf(' ');
                    if (idx <= 0)
                    {
                        Console.WriteLine("Usage: create <roomName> <description>");
                        continue;
                    }
                    string room = rest.Substring(0, idx).Trim();
                    string desc = rest.Substring(idx + 1).Trim();

                    lock (locker)
                    {
                        if (rooms.ContainsKey(room))
                        {
                            Console.WriteLine("Room already exists.");
                        }
                        else
                        {
                            rooms[room] = desc;
                            Console.WriteLine($"Room '/{room}' created.");
                        }
                    }
                }
                // команда удаления комнаты
                else if (line.StartsWith("/delete "))
                {
                    string room = line.Substring(8).Trim();
                    lock (locker)
                    {
                        if (!rooms.ContainsKey(room))
                        {
                            Console.WriteLine("Room not found.");
                            continue;
                        }
                        if (room.Equals("general", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine("Cannot delete 'general' room.");
                            continue;
                        }

                        rooms.Remove(room);

                        // переносим всех пользователей в general
                        foreach (var client in clients.Values)
                        {
                            if (client.Room.Equals(room, StringComparison.OrdinalIgnoreCase))
                            {
                                client.Room = "general";
                                SendMessage(client.TcpClient, $"Room '/{room}' was deleted by admin. You joined room /general");
                            }
                        }

                        Console.WriteLine($"Room '/{room}' deleted.");
                    }
                }
                // бан слова
                else if (line.StartsWith("/ban "))
                {
                    string w = line.Substring(5).Trim();
                    if (string.IsNullOrEmpty(w)) continue;

                    lock (locker)
                    {
                        bannedWords.Add(w);
                        Console.WriteLine($"Word '{w}' banned.");
                    }
                }
                // удаление слова из бана
                else if (line.StartsWith("/unban "))
                {
                    string w = line.Substring(7).Trim();
                    if (string.IsNullOrEmpty(w)) continue;

                    lock (locker)
                    {
                        if (bannedWords.Remove(w))
                            Console.WriteLine($"Word '{w}' removed from banned list.");
                        else
                            Console.WriteLine($"Word '{w}' not found in banned list.");
                    }
                }
                // вывод забаненных слов
                else if (line == "/banwords")
                {
                    lock (locker)
                    {
                        if (bannedWords.Count == 0) Console.WriteLine("(no banned words)");
                        else Console.WriteLine("Banned words: " + string.Join(", ", bannedWords));
                    }
                }
                // вывод списка комнат
                else if (line == "/rooms")
                {
                    lock (locker)
                    {
                        foreach (var kv in rooms)
                        {
                            Console.WriteLine($"/{kv.Key} - {kv.Value}");
                        }
                    }
                }
                else
                {
                    Console.WriteLine("Unknown admin command.");
                }
            }
        }

        // Работа с клиентом
        static void HandleClient(object obj)
        {
            TcpClient tcp = (TcpClient)obj;
            NetworkStream stream = tcp.GetStream();
            byte[] buffer = new byte[8192];
            int read;

            // читаем имя пользователя
            try
            {
                read = stream.Read(buffer, 0, buffer.Length);
            }
            catch
            {
                tcp.Close();
                return;
            }

            if (read <= 0)
            {
                tcp.Close();
                return;
            }

            string username = Encoding.UTF8.GetString(buffer, 0, read).Trim();

            // проверка имени
            if (string.IsNullOrWhiteSpace(username))
            {
                SendMessage(tcp, "INVALID_USERNAME");
                tcp.Close();
                return;
            }

            // регистрируем клиента
            lock (locker)
            {
                if (clients.ContainsKey(username))
                {
                    SendMessage(tcp, "USERNAME_TAKEN");
                    tcp.Close();
                    return;
                }

                clients[username] = new ClientInfo
                {
                    TcpClient = tcp,
                    Username = username,
                    Room = "general",
                    PrivateWith = null,
                    WaitingPrivateRequest = false,
                    PendingPrivateRequestTo = null,
                    PendingPrivateRequestFrom = null
                };
            }

            // отправляем подтверждение
            SendMessage(tcp, "OK");
            SendMessage(tcp, $"you joined room /{clients[username].Room}");

            Console.WriteLine($"{username} connected. Online: {clients.Count}");
            Broadcast($"[SERVER]: {username} joined /{clients[username].Room}", clients[username].Room, username);

            // основной цикл клиента
            while (true)
            {
                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                }
                catch
                {
                    break;
                }

                string msg = Encoding.UTF8.GetString(buffer, 0, read).Trim();
                if (string.IsNullOrEmpty(msg)) continue;

                ClientInfo me;
                lock (locker)
                {
                    if (!clients.TryGetValue(username, out me)) break;
                }

                // если ждём ответа на приват Y/N — обрабатываем
                if (me.WaitingPrivateRequest &&
                    (msg.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                     msg.Equals("N", StringComparison.OrdinalIgnoreCase)))
                {
                    me.WaitingPrivateRequest = false;
                    string requester = me.PendingPrivateRequestFrom;
                    me.PendingPrivateRequestFrom = null;

                    if (!string.IsNullOrEmpty(requester))
                        HandlePrivateResponse(responder: username, requester: requester, response: msg.ToUpperInvariant());

                    continue;
                }

                // приватный запрос /w user
                if (msg.StartsWith("/w ", StringComparison.OrdinalIgnoreCase))
                {
                    string target = msg.Substring(3).Trim();
                    lock (locker)
                    {
                        if (!clients.ContainsKey(target))
                        {
                            SendMessage(me.TcpClient, $"User {target} not found.");
                        }
                        else
                        {
                            var targetClient = clients[target];

                            if (targetClient.PrivateWith != null)
                            {
                                SendMessage(me.TcpClient, $"{target} is already in private chat.");
                            }
                            else if (!string.IsNullOrEmpty(me.PendingPrivateRequestTo))
                            {
                                SendMessage(me.TcpClient, $"You already have a pending private request to {me.PendingPrivateRequestTo}.");
                            }
                            else
                            {
                                // фиксируем запрос
                                targetClient.WaitingPrivateRequest = true;
                                targetClient.PendingPrivateRequestFrom = username;
                                me.PendingPrivateRequestTo = target;

                                SendMessage(targetClient.TcpClient, $"{username} sent request for private chat. accept it? Y/N:");
                                SendMessage(me.TcpClient, $"Private chat request sent to {target}.");
                            }
                        }
                    }
                    continue;
                }

                // команды клиента
                if (msg.StartsWith("/"))
                {
                    string cmd = msg.Substring(1).Trim();

                    // вывести список комнат
                    if (cmd.Equals("rooms", StringComparison.OrdinalIgnoreCase))
                    {
                        StringBuilder sb = new StringBuilder();
                        lock (locker)
                        {
                            foreach (var kv in rooms)
                                sb.AppendLine($"/{kv.Key} - {kv.Value}");
                        }
                        SendMessage(me.TcpClient, sb.ToString().TrimEnd());
                        continue;
                    }

                    // помощь
                    if (cmd.Equals("help", StringComparison.OrdinalIgnoreCase))
                    {
                        SendMessage(me.TcpClient,
                            "Commands:\n" +
                            "/<room_name> - switch room (example: /b)\n" +
                            "/w <user> - private chat request\n" +
                            "/rooms - list rooms\n" +
                            "/help - list commands\n" +
                            "/end or /exitprivate - leave private chat\n" +
                            "/exit - disconnect\n");
                        continue;
                    }

                    // выход из привата
                    if (cmd.Equals("end", StringComparison.OrdinalIgnoreCase) ||
                        cmd.Equals("exitprivate", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(me.PrivateWith))
                        {
                            string partner = me.PrivateWith;

                            lock (locker)
                            {
                                if (clients.ContainsKey(partner))
                                {
                                    SendMessage(clients[partner].TcpClient, $"{username} has left the private chat.");
                                    clients[partner].PrivateWith = null;
                                }

                                me.PrivateWith = null;
                            }

                            SendMessage(me.TcpClient, "You have left the private chat.");
                        }
                        else
                        {
                            SendMessage(me.TcpClient, "You are not in a private chat.");
                        }
                        continue;
                    }

                    // выход из чата
                    if (cmd.Equals("/exit", StringComparison.OrdinalIgnoreCase))
                        break;

                    // переключение комнаты
                    lock (locker)
                    {
                        if (rooms.ContainsKey(cmd))
                        {
                            string oldRoom = me.Room;
                            me.Room = cmd;

                            SendMessage(me.TcpClient, $"you joined room /{cmd}");
                            Broadcast($"[SERVER]: {username} left.", oldRoom, username);
                            Broadcast($"[SERVER]: {username} joined.", cmd, username);
                        }
                        else
                        {
                            SendMessage(me.TcpClient, $"Unknown command or room '{cmd}'");
                        }
                    }

                    continue;
                }

                // проверка запрещённых слов
                bool containsBanned = false;

                lock (locker)
                {
                    foreach (var w in bannedWords)
                    {
                        if (!string.IsNullOrEmpty(w) &&
                            msg.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            containsBanned = true;
                            break;
                        }
                    }
                }

                if (containsBanned)
                {
                    lock (locker)
                    {
                        me.WarnCount++;

                        // если 3-е предупреждение — бан
                        if (me.WarnCount >= 3)
                        {
                            SendMessage(me.TcpClient, "You we're banned for verbal abuse");

                            // уведомляем комнату
                            Broadcast($"[SERVER]: {username} was banned for verbal abuse.", me.Room, username);

                            // уведомляем все комнаты
                            BroadcastToAllExcept($"[SERVER]: {username} was banned for verbal abuse.", username);

                            try { me.TcpClient.Close(); } catch { }
                            clients.Remove(username);

                            Console.WriteLine($"{username} was banned (3 warns).");
                            return;
                        }
                        else
                        {
                            SendMessage(me.TcpClient,
                                "We have detected verbal abuse in your recent messages." +
                                "\nIf this continues you will be given a ban. We know everyone can have bad days," +
                                "\nbut remember to take it easy and communicate responsibly." +
                                "\nWARN(" + me.WarnCount + "/3)");

                            continue; // сообщение не отправляется другим
                        }
                    }
                }

                // обработка "me:" сообщения
                if (msg.StartsWith("me:"))
                {
                    string text = msg.Substring(3).Trim();

                    if (!string.IsNullOrEmpty(me.PrivateWith))
                    {
                        lock (locker)
                        {
                            if (clients.ContainsKey(me.PrivateWith))
                            {
                                SendMessage(clients[me.PrivateWith].TcpClient, $"{username}: {text}");
                            }
                            else
                            {
                                me.PrivateWith = null;
                                SendMessage(me.TcpClient, "Private chat partner disconnected.");
                            }
                        }
                    }
                    else
                    {
                        BroadcastWithPendingSkip($"{username}: {text}", me.Room, username);
                    }

                    continue;
                }

                // отправка сообщения в приват
                if (!string.IsNullOrEmpty(me.PrivateWith))
                {
                    lock (locker)
                    {
                        if (clients.ContainsKey(me.PrivateWith))
                        {
                            SendMessage(clients[me.PrivateWith].TcpClient, $"[PRIVATE {username}]: {msg}");
                        }
                        else
                        {
                            me.PrivateWith = null;
                            SendMessage(me.TcpClient, "Private chat partner disconnected.");
                        }
                    }
                    continue;
                }

                // обычная рассылка публичного сообщения
                BroadcastWithPendingSkip($"{username}: {msg}", me.Room, username);
            }

            // отключение клиента
            lock (locker)
            {
                if (clients.ContainsKey(username))
                {
                    var info = clients[username];

                    if (!string.IsNullOrEmpty(info.PrivateWith) &&
                        clients.ContainsKey(info.PrivateWith))
                    {
                        SendMessage(clients[info.PrivateWith].TcpClient,
                            $"{username} has disconnected. Private chat ended.");

                        clients[info.PrivateWith].PrivateWith = null;
                    }

                    string r = info.Room;
                    clients.Remove(username);

                    Broadcast($"[SERVER]: {username} disconnected.", r, username);
                    Console.WriteLine($"{username} disconnected. Online: {clients.Count}");
                }
            }

            try { tcp.Close(); } catch { }
        }

        // обработка ответа на приват
        static void HandlePrivateResponse(string responder, string requester, string response)
        {
            lock (locker)
            {
                if (!clients.ContainsKey(responder)) return;
                if (!clients.ContainsKey(requester)) return;

                var responderInfo = clients[responder];
                var requesterInfo = clients[requester];

                requesterInfo.PendingPrivateRequestTo = null;

                if (response == "Y")
                {
                    responderInfo.PrivateWith = requester;
                    requesterInfo.PrivateWith = responder;

                    SendMessage(responderInfo.TcpClient, $"You now in private chat with {requester}");
                    SendMessage(requesterInfo.TcpClient, $"You now in private chat with {responder}");
                }
                else
                {
                    SendMessage(requesterInfo.TcpClient, $"{responder} rejected your request.");
                    SendMessage(responderInfo.TcpClient, "Private chat request rejected.");
                }
            }
        }

        // рассылка по комнате
        static void Broadcast(string msg, string room, string exceptUser)
        {
            byte[] data = Encoding.UTF8.GetBytes(msg);
            lock (locker)
            {
                foreach (var pair in clients)
                {
                    var c = pair.Value;

                    if (pair.Key.Equals(exceptUser, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!c.Room.Equals(room, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrEmpty(c.PrivateWith)) continue;

                    try { c.TcpClient.GetStream().Write(data, 0, data.Length); } catch { }
                }
            }
        }

        // рассылка всем, кроме exceptUser
        static void BroadcastToAllExcept(string msg, string exceptUser)
        {
            byte[] data = Encoding.UTF8.GetBytes(msg);
            lock (locker)
            {
                foreach (var pair in clients)
                {
                    if (pair.Key.Equals(exceptUser, StringComparison.OrdinalIgnoreCase)) continue;

                    try { pair.Value.TcpClient.GetStream().Write(data, 0, data.Length); } catch { }
                }
            }
        }

        // рассылка по комнате, но не тем, кто ждёт приватного ответа
        static void BroadcastWithPendingSkip(string msg, string room, string fromUser)
        {
            byte[] data = Encoding.UTF8.GetBytes(msg);

            lock (locker)
            {
                foreach (var pair in clients)
                {
                    var recipient = pair.Value;

                    if (pair.Key.Equals(fromUser, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!recipient.Room.Equals(room, StringComparison.OrdinalIgnoreCase)) continue;

                    if (!string.IsNullOrEmpty(recipient.PrivateWith)) continue;

                    if (!string.IsNullOrEmpty(recipient.PendingPrivateRequestFrom) &&
                        recipient.PendingPrivateRequestFrom.Equals(fromUser, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try { recipient.TcpClient.GetStream().Write(data, 0, data.Length); } catch { }
                }
            }
        }

        // отправка одного сообщения одному клиенту
        static void SendMessage(TcpClient client, string msg)
        {
            byte[] data = Encoding.UTF8.GetBytes(msg);
            try { client.GetStream().Write(data, 0, data.Length); } catch { }
        }
    }
}
