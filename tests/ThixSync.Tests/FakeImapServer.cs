using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ThixSync.Tests;

/// <summary>
/// An IMAP server in the test process (plain TCP on 127.0.0.1), as much of IMAP4rev1 as MailKit and ThixSync's mail storage use:
/// LOGIN and AUTHENTICATE XOAUTH2, NAMESPACE, LIST with SPECIAL-USE attributes, SELECT/EXAMINE, STATUS, UID FETCH (UID, FLAGS,
/// RFC822.SIZE, INTERNALDATE, BODY.PEEK[] and BODY.PEEK[HEADER.FIELDS (…)], X-GM-LABELS), UID SEARCH (ALL, HEADER), UID STORE
/// (flags and Gmail labels), APPEND with APPENDUID, UID MOVE with COPYUID, EXPUNGE, CREATE, DELETE, RENAME. Its quirks can be
/// switched on: a wrong RFC822.SIZE, no keywords, Gmail's labels. Every command is counted.
/// </summary>
internal sealed class FakeImapServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _sessions = [];
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FakeImapFolder> _folders = new(StringComparer.Ordinal);
    private uint _nextValidity = 1000;

    public FakeImapServer(string user = "anna@example.com", string password = "geheim")
    {
        User = user;
        Password = password;
        AddFolder("INBOX");
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string User { get; }

    public string Password { get; }

    /// <summary>Accepted XOAUTH2 token (null: XOAUTH2 not offered).</summary>
    public string? AccessToken { get; set; }

    /// <summary>Gmail: X-GM-EXT-1, labels per message.</summary>
    public bool Gmail { get; set; }

    /// <summary>PERMANENTFLAGS without \* (Exchange): keywords are refused.</summary>
    public bool NoKeywords { get; set; }

    /// <summary>RFC822.SIZE states this many bytes more than the message has (some servers count differently).</summary>
    public int SizeError { get; set; }

    /// <summary>Every command name (FETCH, STORE … with "UID " when by UID) and, for UID FETCH, what it asked for.</summary>
    public List<string> Commands { get; } = [];

    private int _headerReads;

    /// <summary>How many messages had their headers read (BODY.PEEK[HEADER.FIELDS …]).</summary>
    public int HeaderReads => Volatile.Read(ref _headerReads);

    public int CountCommands(string prefix)
    {
        lock (_gate)
        {
            return Commands.Count(command => command.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    public FakeImapFolder AddFolder(string name, string? specialUse = null, bool noSelect = false)
    {
        lock (_gate)
        {
            if (!_folders.TryGetValue(name, out var folder))
            {
                folder = new FakeImapFolder(name, _nextValidity++) { SpecialUse = specialUse, NoSelect = noSelect };
                _folders[name] = folder;
            }

            return folder;
        }
    }

    public FakeImapFolder? Folder(string name)
    {
        lock (_gate)
        {
            return _folders.GetValueOrDefault(name);
        }
    }

    public List<string> FolderNames
    {
        get
        {
            lock (_gate)
            {
                return [.. _folders.Keys.Order(StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>A server like Gmail: INBOX, "[Gmail]" with All Mail, Sent Mail, Drafts, Spam and Trash, labels per message.</summary>
    public static FakeImapServer CreateGmail(string user = "anna@gmail.com", string password = "app-passwort")
    {
        var server = new FakeImapServer(user, password) { Gmail = true };
        server.AddFolder("[Gmail]", noSelect: true);
        server.AddFolder("[Gmail]/All Mail", "\\All");
        server.AddFolder("[Gmail]/Sent Mail", "\\Sent");
        server.AddFolder("[Gmail]/Drafts", "\\Drafts");
        server.AddFolder("[Gmail]/Spam", "\\Junk");
        server.AddFolder("[Gmail]/Trash", "\\Trash");
        return server;
    }

    /// <summary>Gmail: a message in All Mail with labels ("\\Inbox", "Rechnungen" …) and flags.</summary>
    public FakeImapMessage PutGmail(string content, DateTimeOffset received, string[] labels, params string[] flags)
    {
        var message = Put("[Gmail]/All Mail", content, received, flags);
        lock (_gate)
        {
            message.Labels.UnionWith(labels);
            foreach (var label in labels.Where(label => !label.StartsWith('\\')))
            {
                AddFolder(label);
            }
        }

        return message;
    }

    /// <summary>Puts a message into a folder (made when missing).</summary>
    public FakeImapMessage Put(string folder, string content, DateTimeOffset received, params string[] flags)
    {
        lock (_gate)
        {
            var target = _folders.GetValueOrDefault(folder) ?? AddFolder(folder);
            var message = new FakeImapMessage(target.NextUid++, Encoding.UTF8.GetBytes(content.ReplaceLineEndings("\r\n")), received);
            message.Flags.UnionWith(flags);
            target.Messages.Add(message);
            return message;
        }
    }

    /// <summary>A small message with the given Message-ID and subject.</summary>
    public static string Mail(string messageId, string subject, string body = "Hallo", DateTimeOffset? date = null) =>
        $"Message-ID: <{messageId}>\r\nDate: {(date ?? new DateTimeOffset(2026, 1, 2, 9, 30, 0, TimeSpan.Zero)).ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)}\r\n"
        + $"From: Anna <anna@example.com>\r\nTo: Ben <ben@example.com>\r\nSubject: {subject}\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{body}\r\n";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] sessions;
        lock (_gate)
        {
            sessions = [.. _sessions];
        }

        try
        {
            await Task.WhenAll(sessions).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or TimeoutException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            lock (_gate)
            {
                _sessions.Add(Task.Run(() => new Session(this, client).RunAsync(_stop.Token)));
            }
        }
    }

    // ---- One connection --------------------------------------------------------------------------------------------

    private sealed class Session(FakeImapServer server, TcpClient client)
    {
        private readonly NetworkStream _stream = client.GetStream();
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;
        private bool _authenticated;
        private FakeImapFolder? _selected;
        private bool _readOnly;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using (client)
            {
                try
                {
                    await WriteAsync("* OK [CAPABILITY " + Capabilities + "] Fake IMAP ready", cancellationToken);
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var command = await ReadCommandAsync(cancellationToken);
                        if (command is null)
                        {
                            return;
                        }

                        if (!await HandleAsync(command, cancellationToken))
                        {
                            return;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }

        private string Capabilities =>
            "IMAP4rev1 UIDPLUS MOVE SPECIAL-USE NAMESPACE" + (server.AccessToken is not null ? " AUTH=XOAUTH2 SASL-IR" : "") + (server.Gmail ? " X-GM-EXT-1" : "");

        private async Task<bool> HandleAsync(List<object> command, CancellationToken cancellationToken)
        {
            var tag = Text(command[0]);
            var name = Text(command[1]).ToUpperInvariant();
            var args = command.Skip(2).ToList();
            var byUid = false;
            if (name == "UID")
            {
                byUid = true;
                name = Text(args[0]).ToUpperInvariant();
                args = args.Skip(1).ToList();
            }

            lock (server._gate)
            {
                server.Commands.Add((byUid ? "UID " : "") + name + (name == "FETCH" && args.Count > 1 ? " " + Describe(args[1]) : name is "SELECT" or "EXAMINE" && args.Count > 0 ? " " + Utf7.Decode(Text(args[0])) : ""));
            }

            switch (name)
            {
                case "CAPABILITY":
                    await WriteAsync("* CAPABILITY " + Capabilities, cancellationToken);
                    return await OkAsync(tag, cancellationToken);
                case "NOOP" or "CHECK" or "ENABLE" or "ID":
                    return await OkAsync(tag, cancellationToken);
                case "LOGOUT":
                    await WriteAsync("* BYE logging out", cancellationToken);
                    await OkAsync(tag, cancellationToken);
                    return false;
                case "LOGIN":
                    if (Text(args[0]) == server.User && Text(args[1]) == server.Password)
                    {
                        _authenticated = true;
                        await WriteAsync($"{tag} OK [CAPABILITY {Capabilities}] LOGIN completed", cancellationToken);
                        return true;
                    }

                    await WriteAsync($"{tag} NO [AUTHENTICATIONFAILED] Invalid credentials", cancellationToken);
                    return true;
                case "AUTHENTICATE":
                    return await AuthenticateAsync(tag, args, cancellationToken);
            }

            if (!_authenticated)
            {
                await WriteAsync($"{tag} NO not authenticated", cancellationToken);
                return true;
            }

            if (name is "SELECT" or "EXAMINE" or "STATUS" or "CREATE" or "DELETE" or "APPEND")
            {
                args[0] = Utf7.Decode(Text(args[0])); // folder names travel in modified UTF-7 (RFC 3501 5.1.3)
            }
            else if (name == "RENAME")
            {
                args[0] = Utf7.Decode(Text(args[0]));
                args[1] = Utf7.Decode(Text(args[1]));
            }
            else if (name is "MOVE" or "COPY")
            {
                args[1] = Utf7.Decode(Text(args[1]));
            }

            try
            {
                return name switch
                {
                    "NAMESPACE" => await NamespaceAsync(tag, cancellationToken),
                    "LIST" or "LSUB" => await ListAsync(tag, args, cancellationToken),
                    "SELECT" or "EXAMINE" => await SelectAsync(tag, Text(args[0]), name == "EXAMINE", cancellationToken),
                    "CLOSE" or "UNSELECT" => await CloseAsync(tag, name == "CLOSE", cancellationToken),
                    "STATUS" => await StatusAsync(tag, Text(args[0]), cancellationToken),
                    "FETCH" => await FetchAsync(tag, byUid, Text(args[0]), args[1], cancellationToken),
                    "SEARCH" => await SearchAsync(tag, byUid, args, cancellationToken),
                    "STORE" => await StoreAsync(tag, byUid, Text(args[0]), Text(args[1]), args[2], cancellationToken),
                    "MOVE" or "COPY" => await MoveAsync(tag, byUid, Text(args[0]), Text(args[1]), name == "MOVE", cancellationToken),
                    "EXPUNGE" => await ExpungeAsync(tag, byUid && args.Count > 0 ? Text(args[0]) : null, cancellationToken),
                    "APPEND" => await AppendAsync(tag, args, cancellationToken),
                    "CREATE" => await CreateAsync(tag, Text(args[0]), cancellationToken),
                    "DELETE" => await DeleteAsync(tag, Text(args[0]), cancellationToken),
                    "RENAME" => await RenameAsync(tag, Text(args[0]), Text(args[1]), cancellationToken),
                    "SUBSCRIBE" or "UNSUBSCRIBE" => await OkAsync(tag, cancellationToken),
                    _ => await BadAsync(tag, $"unknown command {name}", cancellationToken),
                };
            }
            catch (ImapFailure failure)
            {
                await WriteAsync($"{tag} NO {failure.Message}", cancellationToken);
                return true;
            }
        }

        private async Task<bool> AuthenticateAsync(string tag, List<object> args, CancellationToken cancellationToken)
        {
            if (!string.Equals(Text(args[0]), "XOAUTH2", StringComparison.OrdinalIgnoreCase) || server.AccessToken is null)
            {
                await WriteAsync($"{tag} NO unsupported mechanism", cancellationToken);
                return true;
            }

            string response;
            if (args.Count > 1)
            {
                response = Text(args[1]);
            }
            else
            {
                await WriteAsync("+ ", cancellationToken);
                response = await ReadLineAsync(cancellationToken) ?? "";
            }

            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(response));
            if (decoded == $"user={server.User}\u0001auth=Bearer {server.AccessToken}\u0001\u0001")
            {
                _authenticated = true;
                await WriteAsync($"{tag} OK [CAPABILITY {Capabilities}] AUTHENTICATE completed", cancellationToken);
                return true;
            }

            await WriteAsync($"{tag} NO [AUTHENTICATIONFAILED] Invalid token", cancellationToken);
            return true;
        }

        private async Task<bool> NamespaceAsync(string tag, CancellationToken cancellationToken)
        {
            await WriteAsync("* NAMESPACE ((\"\" \"/\")) NIL NIL", cancellationToken);
            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> ListAsync(string tag, List<object> args, CancellationToken cancellationToken)
        {
            // LIST [(selection)] reference pattern [RETURN (...)]
            var texts = args.Where(arg => arg is not List<object>).Select(Text).ToList();
            var returnAt = texts.FindIndex(text => string.Equals(text, "RETURN", StringComparison.OrdinalIgnoreCase));
            if (returnAt >= 0)
            {
                texts = texts[..returnAt];
            }

            var reference = texts.Count > 0 ? texts[0] : "";
            var pattern = texts.Count > 1 ? texts[1] : "";
            if (pattern.Length == 0)
            {
                await WriteAsync("* LIST (\\Noselect) \"/\" \"\"", cancellationToken);
                return await OkAsync(tag, cancellationToken);
            }

            List<FakeImapFolder> folders;
            lock (server._gate)
            {
                folders = [.. server._folders.Values];
            }

            var regex = "^" + System.Text.RegularExpressions.Regex.Escape(Utf7.Decode(reference + pattern)).Replace("\\*", ".*").Replace("%", "[^/]*") + "$";
            foreach (var folder in folders.OrderBy(folder => folder.Name, StringComparer.Ordinal))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(folder.Name, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    continue;
                }

                var attributes = new List<string>();
                attributes.Add(folders.Any(other => other.Name.StartsWith(folder.Name + "/", StringComparison.Ordinal)) ? "\\HasChildren" : "\\HasNoChildren");
                if (folder.NoSelect)
                {
                    attributes.Add("\\Noselect");
                }

                if (folder.SpecialUse is not null)
                {
                    attributes.Add(folder.SpecialUse);
                }

                await WriteAsync($"* LIST ({string.Join(' ', attributes)}) \"/\" {Quote(Utf7.Encode(folder.Name))}", cancellationToken);
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> SelectAsync(string tag, string name, bool readOnly, CancellationToken cancellationToken)
        {
            var folder = Find(name);
            if (folder.NoSelect)
            {
                throw new ImapFailure("[CANNOT] not selectable");
            }

            _selected = folder;
            _readOnly = readOnly;
            int count;
            uint next;
            lock (server._gate)
            {
                count = folder.Messages.Count;
                next = folder.NextUid;
            }

            await WriteAsync("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)", cancellationToken);
            await WriteAsync($"* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft{(server.NoKeywords ? "" : " \\*")})] flags", cancellationToken);
            await WriteAsync($"* {count} EXISTS", cancellationToken);
            await WriteAsync("* 0 RECENT", cancellationToken);
            await WriteAsync($"* OK [UIDVALIDITY {folder.UidValidity}] uids", cancellationToken);
            await WriteAsync($"* OK [UIDNEXT {next}] next", cancellationToken);
            await WriteAsync($"{tag} OK [{(readOnly ? "READ-ONLY" : "READ-WRITE")}] {(readOnly ? "EXAMINE" : "SELECT")} completed", cancellationToken);
            return true;
        }

        private async Task<bool> CloseAsync(string tag, bool expunge, CancellationToken cancellationToken)
        {
            if (expunge && _selected is { } folder && !_readOnly)
            {
                lock (server._gate)
                {
                    folder.Messages.RemoveAll(message => message.Flags.Contains("\\Deleted"));
                }
            }

            _selected = null;
            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> StatusAsync(string tag, string name, CancellationToken cancellationToken)
        {
            var folder = Find(name);
            int count;
            uint next;
            lock (server._gate)
            {
                count = folder.Messages.Count;
                next = folder.NextUid;
            }

            await WriteAsync($"* STATUS {Quote(Utf7.Encode(name))} (MESSAGES {count} UIDNEXT {next} UIDVALIDITY {folder.UidValidity})", cancellationToken);
            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> FetchAsync(string tag, bool byUid, string set, object items, CancellationToken cancellationToken)
        {
            var folder = Selected();
            var wanted = items is List<object> list ? list.Select(Text).ToList() : [Text(items)];
            foreach (var (message, sequence) in Messages(folder, set, byUid))
            {
                var parts = new List<string>();
                var literal = (byte[]?)null;
                var literalName = "";
                if (byUid || wanted.Any(item => item.Equals("UID", StringComparison.OrdinalIgnoreCase)))
                {
                    parts.Add($"UID {message.Uid}");
                }

                foreach (var item in wanted.Select(item => item.ToUpperInvariant()))
                {
                    switch (item)
                    {
                        case "FLAGS":
                            lock (server._gate)
                            {
                                parts.Add($"FLAGS ({string.Join(' ', message.Flags.Order(StringComparer.Ordinal))})");
                            }

                            break;
                        case "RFC822.SIZE":
                            parts.Add($"RFC822.SIZE {message.Content.Length + server.SizeError}");
                            break;
                        case "INTERNALDATE":
                            parts.Add($"INTERNALDATE \"{message.Received.ToUniversalTime().ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture)} +0000\"");
                            break;
                        case "X-GM-LABELS":
                            lock (server._gate)
                            {
                                parts.Add($"X-GM-LABELS ({string.Join(' ', message.Labels.Order(StringComparer.Ordinal).Select(Quote))})");
                            }

                            break;
                        case "X-GM-MSGID" or "X-GM-THRID" or "UID" or "MODSEQ":
                            break;
                        case "BODY.PEEK[]" or "BODY[]" or "RFC822":
                            literal = message.Content;
                            literalName = "BODY[]";
                            if (item is "BODY[]" or "RFC822")
                            {
                                lock (server._gate)
                                {
                                    message.Flags.Add("\\Seen");
                                }
                            }

                            break;
                        default:
                            if (item.StartsWith("BODY.PEEK[HEADER.FIELDS", StringComparison.Ordinal))
                            {
                                var fields = item[(item.IndexOf('(') + 1)..item.IndexOf(')')].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                literal = HeaderFields(message.Content, fields);
                                Interlocked.Increment(ref server._headerReads);
                                literalName = item.Replace("BODY.PEEK", "BODY", StringComparison.Ordinal);
                            }

                            break;
                    }
                }

                var line = $"* {sequence} FETCH ({string.Join(' ', parts)}";
                if (literal is null)
                {
                    await WriteAsync(line + ")", cancellationToken);
                    continue;
                }

                await WriteRawAsync(Encoding.ASCII.GetBytes($"{line} {literalName} {{{literal.Length}}}\r\n"), cancellationToken);
                await WriteRawAsync(literal, cancellationToken);
                await WriteAsync(")", cancellationToken);
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> SearchAsync(string tag, bool byUid, List<object> args, CancellationToken cancellationToken)
        {
            var folder = Selected();
            var terms = args.Select(Text).ToList();
            if (terms.Count > 1 && terms[0].Equals("CHARSET", StringComparison.OrdinalIgnoreCase))
            {
                terms = terms[2..];
            }

            IEnumerable<FakeImapMessage> found;
            lock (server._gate)
            {
                found = [.. folder.Messages];
            }

            for (var index = 0; index < terms.Count; index++)
            {
                switch (terms[index].ToUpperInvariant())
                {
                    case "ALL":
                        break;
                    case "HEADER":
                        var field = terms[index + 1];
                        var value = terms[index + 2];
                        index += 2;
                        found = found.Where(message => HeaderValue(message.Content, field)?.Contains(value, StringComparison.OrdinalIgnoreCase) == true).ToList();
                        break;
                    case "NOT":
                        if (terms[index + 1].Equals("DELETED", StringComparison.OrdinalIgnoreCase))
                        {
                            found = found.Where(message => !message.Flags.Contains("\\Deleted")).ToList();
                            index++;
                        }

                        break;
                    case "UNDELETED":
                        found = found.Where(message => !message.Flags.Contains("\\Deleted")).ToList();
                        break;
                    default:
                        throw new ImapFailure($"search term {terms[index]} not supported");
                }
            }

            List<FakeImapMessage> all;
            lock (server._gate)
            {
                all = [.. folder.Messages];
            }

            var numbers = found.Select(message => byUid ? message.Uid : (uint)(all.IndexOf(message) + 1));
            await WriteAsync("* SEARCH" + string.Concat(numbers.Select(number => " " + number)), cancellationToken);
            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> StoreAsync(string tag, bool byUid, string set, string what, object values, CancellationToken cancellationToken)
        {
            var folder = Selected();
            if (_readOnly)
            {
                throw new ImapFailure("read-only");
            }

            var items = values is List<object> list ? list.Select(Text).ToList() : [Text(values)];
            var silent = what.EndsWith(".SILENT", StringComparison.OrdinalIgnoreCase);
            var kind = what.ToUpperInvariant().Replace(".SILENT", "", StringComparison.Ordinal);
            foreach (var (message, sequence) in Messages(folder, set, byUid))
            {
                lock (server._gate)
                {
                    var target = kind.Contains("X-GM-LABELS", StringComparison.Ordinal) ? message.Labels : message.Flags;
                    if (target == message.Flags && server.NoKeywords && items.Any(item => !item.StartsWith('\\')))
                    {
                        throw new ImapFailure("[CANNOT] keywords not supported");
                    }

                    if (kind.StartsWith('+'))
                    {
                        target.UnionWith(items);
                    }
                    else if (kind.StartsWith('-'))
                    {
                        target.ExceptWith(items);
                    }
                    else
                    {
                        var keepDeleted = target == message.Flags && message.Flags.Contains("\\Deleted") && !items.Contains("\\Deleted");
                        target.Clear();
                        target.UnionWith(items);
                        if (keepDeleted)
                        {
                            target.Add("\\Deleted");
                        }
                    }
                }

                if (!silent)
                {
                    await WriteAsync($"* {sequence} FETCH (UID {message.Uid} FLAGS ({string.Join(' ', message.Flags.Order(StringComparer.Ordinal))}))", cancellationToken);
                }
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> MoveAsync(string tag, bool byUid, string set, string destination, bool move, CancellationToken cancellationToken)
        {
            var folder = Selected();
            var target = Find(destination);
            var moved = Messages(folder, set, byUid).ToList();
            var oldUids = new List<uint>();
            var newUids = new List<uint>();
            lock (server._gate)
            {
                foreach (var (message, _) in moved)
                {
                    var copy = new FakeImapMessage(target.NextUid++, message.Content, message.Received);
                    copy.Flags.UnionWith(message.Flags);
                    copy.Labels.UnionWith(message.Labels);
                    target.Messages.Add(copy);
                    oldUids.Add(message.Uid);
                    newUids.Add(copy.Uid);
                }
            }

            await WriteAsync($"* OK [COPYUID {target.UidValidity} {string.Join(',', oldUids)} {string.Join(',', newUids)}] copied", cancellationToken);
            if (move)
            {
                foreach (var (_, sequence) in moved.OrderByDescending(pair => pair.Sequence))
                {
                    lock (server._gate)
                    {
                        folder.Messages.RemoveAt(sequence - 1);
                    }

                    await WriteAsync($"* {sequence} EXPUNGE", cancellationToken);
                }
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> ExpungeAsync(string tag, string? set, CancellationToken cancellationToken)
        {
            var folder = Selected();
            var only = set is null ? null : Messages(folder, set, true).Select(pair => pair.Message).ToHashSet();
            List<int> gone;
            lock (server._gate)
            {
                gone = folder.Messages.Select((message, index) => (message, index))
                    .Where(pair => pair.message.Flags.Contains("\\Deleted") && (only is null || only.Contains(pair.message)))
                    .Select(pair => pair.index + 1).OrderDescending().ToList();
                foreach (var sequence in gone)
                {
                    folder.Messages.RemoveAt(sequence - 1);
                }
            }

            foreach (var sequence in gone)
            {
                await WriteAsync($"* {sequence} EXPUNGE", cancellationToken);
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> AppendAsync(string tag, List<object> args, CancellationToken cancellationToken)
        {
            var folder = Find(Text(args[0]));
            var flags = args.OfType<List<object>>().FirstOrDefault()?.Select(Text).ToList() ?? [];
            var date = args.Skip(1).Where(arg => arg is string).Select(Text).FirstOrDefault(text => text.Contains('-', StringComparison.Ordinal));
            var content = args.OfType<byte[]>().LastOrDefault() ?? throw new ImapFailure("no message");
            var received = date is null
                ? DateTimeOffset.UtcNow
                : DateTimeOffset.ParseExact(date.Trim(), ["d-MMM-yyyy HH:mm:ss zzz", "dd-MMM-yyyy HH:mm:ss zzz"], CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces);
            FakeImapMessage message;
            lock (server._gate)
            {
                if (server.NoKeywords && flags.Any(flag => !flag.StartsWith('\\')))
                {
                    flags = [.. flags.Where(flag => flag.StartsWith('\\'))];
                }

                // Gmail: every message lives in "All Mail"; appending to a folder gives it that folder's label (and a message Gmail has
                // already, by its Message-ID, only gets the label)
                string? label = null;
                if (server.Gmail && folder.SpecialUse is not ("\\All" or "\\Trash" or "\\Junk"))
                {
                    label = folder.Name == "INBOX" ? "\\Inbox" : folder.SpecialUse == "\\Sent" ? "\\Sent" : folder.SpecialUse == "\\Drafts" ? "\\Draft" : folder.Name;
                    folder = server._folders.Values.First(each => each.SpecialUse == "\\All");
                }

                var messageId = HeaderValue(content, "Message-ID");
                message = server.Gmail && messageId is not null
                    ? folder.Messages.FirstOrDefault(each => HeaderValue(each.Content, "Message-ID") == messageId) ?? Add()
                    : Add();
                if (label is not null)
                {
                    message.Labels.Add(label);
                }

                FakeImapMessage Add()
                {
                    var added = new FakeImapMessage(folder.NextUid++, content, received);
                    added.Flags.UnionWith(flags);
                    folder.Messages.Add(added);
                    return added;
                }
            }

            if (_selected == folder)
            {
                await WriteAsync($"* {folder.Messages.Count} EXISTS", cancellationToken);
            }

            await WriteAsync($"{tag} OK [APPENDUID {folder.UidValidity} {message.Uid}] APPEND completed", cancellationToken);
            return true;
        }

        private async Task<bool> CreateAsync(string tag, string name, CancellationToken cancellationToken)
        {
            lock (server._gate)
            {
                if (server._folders.ContainsKey(name.TrimEnd('/')))
                {
                    throw new ImapFailure("[ALREADYEXISTS] exists");
                }
            }

            server.AddFolder(name.TrimEnd('/'));
            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> DeleteAsync(string tag, string name, CancellationToken cancellationToken)
        {
            lock (server._gate)
            {
                if (name == "INBOX" || !server._folders.Remove(name))
                {
                    throw new ImapFailure("[NONEXISTENT] no such folder");
                }
            }

            return await OkAsync(tag, cancellationToken);
        }

        private async Task<bool> RenameAsync(string tag, string from, string to, CancellationToken cancellationToken)
        {
            lock (server._gate)
            {
                foreach (var folder in server._folders.Values.Where(folder => folder.Name == from || folder.Name.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
                {
                    server._folders.Remove(folder.Name);
                    folder.Name = to + folder.Name[from.Length..];
                    server._folders[folder.Name] = folder;
                }
            }

            return await OkAsync(tag, cancellationToken);
        }

        // ---- Helpers ---------------------------------------------------------------------------------------------

        private FakeImapFolder Find(string name)
        {
            lock (server._gate)
            {
                var key = string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : name;
                return server._folders.GetValueOrDefault(key) ?? throw new ImapFailure("[TRYCREATE] no such folder");
            }
        }

        private FakeImapFolder Selected() => _selected ?? throw new ImapFailure("no folder selected");

        /// <summary>The messages of a sequence set ("1:*", "3,5:7") by UID or by number, with their numbers.</summary>
        private List<(FakeImapMessage Message, int Sequence)> Messages(FakeImapFolder folder, string set, bool byUid)
        {
            List<FakeImapMessage> all;
            lock (server._gate)
            {
                all = [.. folder.Messages];
            }

            var result = new List<(FakeImapMessage, int)>();
            var last = byUid ? (all.Count == 0 ? 0 : all[^1].Uid) : (uint)all.Count;
            foreach (var part in set.Split(','))
            {
                var bounds = part.Split(':');
                uint Parse(string text) => text == "*" ? last : uint.Parse(text, CultureInfo.InvariantCulture);
                var low = Parse(bounds[0]);
                var high = bounds.Length > 1 ? Parse(bounds[1]) : low;
                if (low > high)
                {
                    (low, high) = (high, low);
                }

                for (var index = 0; index < all.Count; index++)
                {
                    var number = byUid ? all[index].Uid : (uint)(index + 1);
                    if (number >= low && number <= high && !result.Any(pair => pair.Item1 == all[index]))
                    {
                        result.Add((all[index], index + 1));
                    }
                }
            }

            return result;
        }

        private static byte[] HeaderFields(byte[] content, string[] fields)
        {
            var text = Encoding.UTF8.GetString(content);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var header = end < 0 ? text : text[..(end + 2)];
            var builder = new StringBuilder();
            var keep = false;
            foreach (var line in header.Split("\r\n"))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                if (line[0] is not (' ' or '\t'))
                {
                    var colon = line.IndexOf(':');
                    keep = colon > 0 && fields.Contains(line[..colon].Trim(), StringComparer.OrdinalIgnoreCase);
                }

                if (keep)
                {
                    builder.Append(line).Append("\r\n");
                }
            }

            builder.Append("\r\n");
            return Encoding.UTF8.GetBytes(builder.ToString());
        }

        private static string? HeaderValue(byte[] content, string field)
        {
            var lines = Encoding.UTF8.GetString(HeaderFields(content, [field])).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? null : lines[0][(lines[0].IndexOf(':') + 1)..].Trim();
        }

        private static string Describe(object item) => item is List<object> list ? "(" + string.Join(' ', list.Select(Describe)) + ")" : Text(item);

        private static string Text(object token) => token switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            List<object> list => string.Join(' ', list.Select(Text)),
            _ => "",
        };

        private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

        private async Task<bool> OkAsync(string tag, CancellationToken cancellationToken)
        {
            await WriteAsync($"{tag} OK completed", cancellationToken);
            return true;
        }

        private async Task<bool> BadAsync(string tag, string message, CancellationToken cancellationToken)
        {
            await WriteAsync($"{tag} BAD {message}", cancellationToken);
            return true;
        }

        private Task WriteAsync(string line, CancellationToken cancellationToken) => WriteRawAsync(Encoding.UTF8.GetBytes(line + "\r\n"), cancellationToken);

        private async Task WriteRawAsync(byte[] bytes, CancellationToken cancellationToken) => await _stream.WriteAsync(bytes, cancellationToken);

        // ---- Reading commands (atoms, quoted strings, lists, literals) -------------------------------------------

        private async Task<List<object>?> ReadCommandAsync(CancellationToken cancellationToken)
        {
            var line = await ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return null;
            }

            var tokens = new List<object>();
            var stack = new Stack<List<object>>();
            stack.Push(tokens);
            var position = 0;
            while (true)
            {
                if (position >= line.Length)
                {
                    return tokens;
                }

                var character = line[position];
                if (character == ' ')
                {
                    position++;
                }
                else if (character == '(')
                {
                    var list = new List<object>();
                    stack.Peek().Add(list);
                    stack.Push(list);
                    position++;
                }
                else if (character == ')')
                {
                    stack.Pop();
                    position++;
                }
                else if (character == '"')
                {
                    var builder = new StringBuilder();
                    position++;
                    while (line[position] != '"')
                    {
                        if (line[position] == '\\')
                        {
                            position++;
                        }

                        builder.Append(line[position++]);
                    }

                    position++;
                    stack.Peek().Add(builder.ToString());
                }
                else if (character == '{' && line.EndsWith('}') && line.LastIndexOf('{') == position)
                {
                    var length = int.Parse(line[(position + 1)..^1].TrimEnd('+'), CultureInfo.InvariantCulture);
                    if (!line.EndsWith("+}", StringComparison.Ordinal))
                    {
                        await WriteAsync("+ Ready for literal data", cancellationToken);
                    }

                    stack.Peek().Add(await ReadBytesAsync(length, cancellationToken));
                    line = await ReadLineAsync(cancellationToken) ?? "";
                    position = 0;
                }
                else
                {
                    var start = position;
                    var depth = 0;
                    while (position < line.Length && (depth > 0 || line[position] is not (' ' or ')' or '(')))
                    {
                        depth += line[position] == '[' ? 1 : line[position] == ']' ? -1 : 0;
                        position++;
                    }

                    stack.Peek().Add(line[start..position]);
                }
            }
        }

        private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var bytes = new List<byte>();
            while (true)
            {
                if (_start == _end && !await FillAsync(cancellationToken))
                {
                    return null;
                }

                var value = _buffer[_start++];
                if (value == '\n')
                {
                    if (bytes.Count > 0 && bytes[^1] == '\r')
                    {
                        bytes.RemoveAt(bytes.Count - 1);
                    }

                    return Encoding.UTF8.GetString(bytes.ToArray());
                }

                bytes.Add(value);
            }
        }

        private async Task<byte[]> ReadBytesAsync(int length, CancellationToken cancellationToken)
        {
            var result = new byte[length];
            var done = 0;
            while (done < length)
            {
                if (_start == _end && !await FillAsync(cancellationToken))
                {
                    throw new IOException("closed in a literal");
                }

                var take = Math.Min(length - done, _end - _start);
                Array.Copy(_buffer, _start, result, done, take);
                _start += take;
                done += take;
            }

            return result;
        }

        private async Task<bool> FillAsync(CancellationToken cancellationToken)
        {
            _start = 0;
            _end = await _stream.ReadAsync(_buffer, cancellationToken);
            return _end > 0;
        }
    }

    private sealed class ImapFailure(string message) : Exception(message);
}

/// <summary>The modified UTF-7 of IMAP folder names (RFC 3501 5.1.3): "Müller & Söhne" ↔ "M&amp;APw-ller &amp;- S&amp;APY-hne".</summary>
internal static class Utf7
{
    public static string Encode(string text)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < text.Length;)
        {
            var character = text[index];
            if (character == '&')
            {
                builder.Append("&-");
                index++;
            }
            else if (character is >= ' ' and <= '~')
            {
                builder.Append(character);
                index++;
            }
            else
            {
                var start = index;
                while (index < text.Length && text[index] is not (>= ' ' and <= '~'))
                {
                    index++;
                }

                var bytes = Encoding.BigEndianUnicode.GetBytes(text[start..index]);
                builder.Append('&').Append(Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', ',')).Append('-');
            }
        }

        return builder.ToString();
    }

    public static string Decode(string text)
    {
        var builder = new StringBuilder();
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '&')
            {
                builder.Append(text[index]);
                continue;
            }

            var end = text.IndexOf('-', index);
            if (end < 0)
            {
                builder.Append(text[index..]);
                break;
            }

            var encoded = text[(index + 1)..end].Replace(',', '/');
            if (encoded.Length == 0)
            {
                builder.Append('&');
            }
            else
            {
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                builder.Append(Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(encoded)));
            }

            index = end;
        }

        return builder.ToString();
    }
}

internal sealed class FakeImapFolder(string name, uint uidValidity)
{
    public string Name { get; set; } = name;

    public uint UidValidity { get; } = uidValidity;

    public uint NextUid { get; set; } = 1;

    public string? SpecialUse { get; init; }

    public bool NoSelect { get; init; }

    public List<FakeImapMessage> Messages { get; } = [];
}

internal sealed class FakeImapMessage(uint uid, byte[] content, DateTimeOffset received)
{
    public uint Uid { get; } = uid;

    public byte[] Content { get; } = content;

    public DateTimeOffset Received { get; } = received;

    public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Labels { get; } = new(StringComparer.Ordinal);

    public string Text => Encoding.UTF8.GetString(Content);
}
