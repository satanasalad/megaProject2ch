using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ChatClient
{
    class Program
    {
        static bool waitingPrivateResponse = false;  // ждём ответа Y/N на приватный запрос
        static bool inPrivateChat = false;           // находимся ли в приватном чате
        static string privateTarget = "";            // собеседник в приватном чате
        static string currentRoom = "";              // текущая комната
        static NetworkStream stream;                 // поток соединения
        static string usernameGlobal = "";           // наш логин

        static void Main(string[] args)
        {
            try
            {
                TcpClient client = new TcpClient();
                client.Connect("127.0.0.1", 5050);
                stream = client.GetStream();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Unable to connect to server: " + ex.Message);
                return;
            }

            // ввод логина
            string username = "";
            while (true)
            {
                Console.Write("Enter your username: ");
                username = Console.ReadLine();
                if (string.IsNullOrWhiteSpace(username)) continue;

                byte[] data = Encoding.UTF8.GetBytes(username);
                stream.Write(data, 0, data.Length);

                byte[] buffer = new byte[8192];
                int bytes = stream.Read(buffer, 0, buffer.Length);

                if (bytes == 0)
                {
                    Console.WriteLine("Server closed connection.");
                    return;
                }

                string resp = Encoding.UTF8.GetString(buffer, 0, bytes);

                // имя занято
                if (resp == "USERNAME_TAKEN")
                {
                    Console.WriteLine("Username already taken, try another.");
                    continue;
                }

                // имя принято
                if (resp == "OK")
                {
                    // получаем комнату
                    bytes = stream.Read(buffer, 0, buffer.Length);

                    if (bytes > 0)
                    {
                        string roomMsg = Encoding.UTF8.GetString(buffer, 0, bytes);

                        if (roomMsg.StartsWith("you joined room /"))
                        {
                            currentRoom = roomMsg.Substring("you joined room /".Length).Trim();
                            usernameGlobal = username;

                            Console.WriteLine("Username accepted!");
                            Console.WriteLine(roomMsg);
                            break;
                        }
                        else
                        {
                            usernameGlobal = username;
                            Console.WriteLine("Username accepted!");
                            Console.WriteLine(roomMsg);
                            break;
                        }
                    }
                    else
                    {
                        usernameGlobal = username;
                        Console.WriteLine("Username accepted!");
                        break;
                    }
                }
                else if (resp.StartsWith("you joined room /"))
                {
                    currentRoom = resp.Substring("you joined room /".Length).Trim();
                    usernameGlobal = username;

                    Console.WriteLine("Username accepted!");
                    Console.WriteLine(resp);
                    break;
                }
                else
                {
                    Console.WriteLine(resp);
                }
            }

            // поток приёма сообщений
            Thread listenThread = new Thread(Listen);
            listenThread.IsBackground = true;
            listenThread.Start();

            Console.WriteLine("Connected! Type messages or commands. Type /help for commands.");

            // основной цикл ввода
            while (true)
            {
                string input = Console.ReadLine();
                if (string.IsNullOrEmpty(input)) continue;

                // выход клиента
                if (input.Equals("/exit", StringComparison.OrdinalIgnoreCase))
                {
                    try { stream.Close(); } catch { }
                    Environment.Exit(0);
                }

                // ответ на приватный запрос Y/N
                if (waitingPrivateResponse &&
                    (input.Equals("Y", StringComparison.OrdinalIgnoreCase) ||
                     input.Equals("N", StringComparison.OrdinalIgnoreCase)))
                {
                    byte[] resp = Encoding.UTF8.GetBytes(input.ToUpperInvariant());
                    stream.Write(resp, 0, resp.Length);
                    waitingPrivateResponse = false;
                    continue;
                }

                // выход из приватного чата
                if (input.Equals("/end", StringComparison.OrdinalIgnoreCase) ||
                    input.Equals("/exitprivate", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("you have left private chat");

                    byte[] d = Encoding.UTF8.GetBytes(input);
                    stream.Write(d, 0, d.Length);

                    inPrivateChat = false;
                    privateTarget = "";

                    continue;
                }

                // в приватном чате обычное сообщение
                if (inPrivateChat && !input.StartsWith("/"))
                {
                    Console.WriteLine("me: " + input);

                    byte[] d = Encoding.UTF8.GetBytes(input);
                    stream.Write(d, 0, d.Length);

                    continue;
                }

                // действие me:
                if (input.StartsWith("me:"))
                {
                    Console.WriteLine("me: " + input.Substring(3).Trim());

                    byte[] d = Encoding.UTF8.GetBytes(input);
                    stream.Write(d, 0, d.Length);

                    continue;
                }

                // запрос на приватный чат
                if (input.StartsWith("/w "))
                {
                    Console.WriteLine("me: " + input);

                    byte[] d = Encoding.UTF8.GetBytes(input);
                    stream.Write(d, 0, d.Length);

                    continue;
                }

                // команды
                if (input.StartsWith("/"))
                {
                    byte[] d = Encoding.UTF8.GetBytes(input);
                    stream.Write(d, 0, d.Length);
                    continue;
                }

                // обычное публичное сообщение
                Console.WriteLine("me: " + input);

                byte[] msgb = Encoding.UTF8.GetBytes(input);
                stream.Write(msgb, 0, msgb.Length);
            }
        }

        // поток прослушивания сервера
        static void Listen()
        {
            byte[] buffer = new byte[8192];

            while (true)
            {
                int bytes = 0;

                try
                {
                    bytes = stream.Read(buffer, 0, buffer.Length);
                }
                catch
                {
                    break;
                }

                if (bytes == 0) break;

                string msg = Encoding.UTF8.GetString(buffer, 0, bytes);

                // смена комнаты
                if (msg.StartsWith("you joined room /"))
                {
                    currentRoom = msg.Substring("you joined room /".Length).Trim();
                    Console.WriteLine(msg);
                    continue;
                }

                // запрос на приват
                if (msg.IndexOf("sent request for private chat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("sent private request", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("wants to start a private chat", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    waitingPrivateResponse = true;
                    Console.WriteLine(msg);
                    continue;
                }

                // приватный чат начался
                if (msg.IndexOf("You now in private chat with", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("accepted, private chat started", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("accepted private chat", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    inPrivateChat = true;

                    int idx = msg.LastIndexOf("with ");
                    if (idx >= 0)
                    {
                        privateTarget = msg.Substring(idx + 5).Trim();
                    }

                    Console.WriteLine(msg);
                    continue;
                }

                // выход собеседника из привата
                if (msg.IndexOf("has left the private chat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("has disconnected. Private chat ended", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("disconnected, private chat closed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("left private chat", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    inPrivateChat = false;
                    privateTarget = "";
                    Console.WriteLine(msg);
                    continue;
                }

                // предупреждение WARN
                if (msg.IndexOf("We have detected verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("WARN(", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Console.WriteLine(msg);
                    continue;
                }

                // бан
                if (msg.IndexOf("You we're banned for verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("You were banned for verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("was banned for verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Console.WriteLine(msg);

                    if (msg.IndexOf("You we're banned for verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        msg.IndexOf("You were banned for verbal abuse", StringComparison.OrdinalIgnoreCase) >= 0)
                        Environment.Exit(0);

                    continue;
                }

                // приватные сообщения
                if (msg.StartsWith("[PRIVATE "))
                {
                    Console.WriteLine(msg);
                    continue;
                }

                // обычные сообщения
                Console.WriteLine(msg);
            }
        }
    }
}
