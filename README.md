# AdvancedDNV (Nylium Dynamic Variables)

> Binary, hierarchical data storage & exchange library for .NET
> Used in **Nylium services** (launcher, API, server)

---

## ✨ Overview

**AdvancedDNV** is a compact binary format with a small API for:

- persisting variables in `.dnv` files (optionally password-protected)
- automatic saving (autosave)
- building and reading network frames (`DNVFrame`)

It can be compared to **JSON**, but:

- data is stored **in binary**, each value keeps its **type**
- structure is **hierarchical** (containers and values)
- `.dnv` files can be **encrypted with a password** (AES)
- large files are **compressed** (zstd)
- optimized for backend & services

### ⚠️ Memory model

All data is **kept entirely in RAM** for the lifetime of the `DNV` / `DNVFrame` instance.
As a result:

- data access is very fast
- no partial loading or streaming is used
- memory usage grows with data size

**Recommended for:** configuration, runtime state, service metadata — small to medium datasets.
Not recommended for very large datasets.

---

## 📂 Repository

| Project | Description |
|---|---|
| `AdvancedDNV` | The library (`AdvancedDNV.dll`) |
| `AdvancedDNV.Tests` | Unit tests, format-compatibility tests (reference files in `Fixtures`), benchmarks |
| `ConsoleDNVReader` | Console tool — opens a `.dnv` file and prints its whole tree and metadata |
| `DNVViewer` | Desktop viewer (Avalonia) for `.dnv` files and frames sent while debugging — see [below](#-debugging-with-dnv-viewer) |
| `DNVViewer.Tests` | Headless UI tests of the viewer |
| `DNVViewer.Installer` | WiX 5 MSI installer of the viewer |

**Requirements:** .NET 10. The library depends only on `ZstdSharp.Port`.

```
dotnet build -c Release          # whole solution
dotnet test                      # all tests
```

---

## 🧱 Architecture

```
DNV / DNVFrame
 ├── main (Container)      – your data
 │    ├── Container
 │    │    └── Value
 │    └── Value
 └── MetaData (Container)  – maintained by the library
```

| Element | Description |
|---|---|
| `DNV` | File handler: open/save, autosave, encryption, compression, metadata |
| `DNVFrame` | In-memory frame for network transfer / export / import |
| `Container` | Hierarchical structure (like a folder) |
| `Value` | Single typed variable |

---

## 📦 Supported data types

| Group | Types |
|---|---|
| Logical / text | `bool`, `string` |
| Integers | `byte`, `short`, `int`, `long`, `ushort`, `uint`, `ulong` (also `sbyte`, `char` via `Set(object)`) |
| Floating-point | `float`, `double`, `decimal` |
| Date & special | `DateTime`, `TimeSpan`, `Guid` |
| Arrays | `byte[]`, `int[]`, `long[]`, `double[]`, `string[]` (and `List<>` of these element types) |

Notes:

- Integers are stored in the **smallest type that fits** (`byte` → `short` → `int` → `long`).
  Reading with `Get<T>()` converts to the requested type (a fraction read as an integer is truncated).
- `enum` values are stored as their **name**; any other type is stored as text (`ToString()`).
- `Set(null)` clears a value.
- **Empty strings and empty arrays are not written** to files or frames — after reading they are "not set".

---

## 📁 Container

Containers behave like folders.

- the indexer returns a sub-container and **creates it if it does not exist**
- names cannot be empty or contain any of `@ # $ % * ; " ?`
- one lock per tree — a container and everything in it is thread-safe

```csharp
Container user = main["User"];
Container sub  = main["User"]["subfolder"];

Container[] children = user.GetContainers();   // sorted by name
Value[]     values   = user.GetValues();       // sorted by name

sub.DropContainer();                           // removes it from its parent
```

`ValueUpdated` event fires on any change inside the container (used by `DNV` for autosave).

---

## 🧩 Value

Represents a single stored variable — created on first access, typed, change-tracked and thread-safe.

```csharp
// Setting (three ways)
user.Value("Name").Set("Tiktak133");
user.SetValue("Name", "Tiktak133");
user.SetValues(
    ("Name", "Tiktak133"),
    ("Level", 69)
);

// Reading
string? name  = user.Value("Name").Get<string?>();   // default(T) when not set
int     level = user.Value("Level").Get(1);          // 1 when not set
bool    has   = user.Value("Level").IsSet();

// Modifying
user.Value("Level").Add(1);       // numbers: addition (not set = 0); text: appends
user.Value("Level").Drop();       // removes the value
```

---

## 🧠 DNV

Main file handler.

### Constructors

```csharp
DNV(string filePath)                                   // no password, autosave on (30 s)
DNV(string filePath, bool AutoSave)
DNV(string filePath, int AutoSaveDelayMs)              // 0 or less disables autosave
DNV(string filePath, string Password)
DNV(string filePath, string Password, bool AutoSave)
DNV(string filePath, string Password, int AutoSaveDelayMs)
```

### Lifecycle

| Member | What it does |
|---|---|
| `Open()` | Loads the file into memory (or starts empty if the file does not exist). **Required before using `main`.** |
| `main` | Root container with your data |
| `Save()` | Writes the file — skipped when nothing changed since the last save |
| `SaveAndClose()` | `Save()` + `Close()` |
| `Close()` | Closes **without saving** — unsaved changes are lost |
| `Meta` | File metadata: `author`, `editor`, `created`, `edited`, `numberOfOpening`, `numberOfSaving`, `isEncrypted`, `isCompressed`, sizes |

Behaviour worth knowing:

- **Autosave** writes the file after `AutoSaveDelayMs` of no changes, but no later than 5× that delay after the first
  unsaved change (so constant changes are saved too). A failed autosave is retried every 5 s.
- **Atomic save** — data goes to a temporary file which then replaces the original, so an interrupted save does not
  corrupt the file. A copy of the previous version is kept as `<file>.bak` (first save in a session, then at most every 10 min).
- **Wrong password** → `CryptographicException`; damaged unencrypted data → `FormatException`;
  missing password for an encrypted file → `Exception("Password is required")`.
- One `DNV` object is thread-safe. Two `DNV` objects (or two processes) on the same file are **not** coordinated.
- Files in the older, pre-AdvancedDNV format are still readable.

---

## 🧬 DNVFrame

Lightweight data frame for network transfer and export / import. No metadata to manage, no autosave.

```csharp
DNVFrame()                       // empty frame
DNVFrame(byte[] data)            // frame received as bytes
DNVFrame(string base64)          // frame received as text
byte[] SendToByte()              // frame → bytes
string SendToString()            // frame → Base64 text (JSON, clipboard, logs…)
DNVFrame Container.ExtractToFrame()   // copy of a container as main of a new frame
```

- A damaged or truncated frame (or text that is not valid Base64) throws `FormatException`.
- `new DNVFrame(byte[])` decodes the array **in place** and keeps pointing into it (no copy) —
  do not modify or reuse the array afterwards (e.g. do not return it to `ArrayPool`).
- Prefer `byte[]` for network transfer — Base64 is about 33% larger.

---

## 🔐 Security

| Part | Protection |
|---|---|
| `.dnv` data **with password** | AES-256-CBC, key from PBKDF2-SHA256 (5 000 iterations) with a random salt; the salt/key is renewed at most every 10 min |
| `.dnv` data **without password** | none (only zstd compression for data over 1 MB) |
| `.dnv` metadata | XOR obfuscation — **not encryption** |
| `DNVFrame` | XOR obfuscation — **not encryption**; secure the transport (e.g. TLS) yourself |

Without a password a file is not human-readable, but it is not protected either.

---

## 🔁 Example – create & save

```csharp
DNV dnv = new("data.dnv", "secret-password", AutoSave: true);
dnv.Open();

Container settings = dnv.main["Settings"];
settings.Value("Volume").Set(80);         // [main/Settings < Volume = 80]
settings.Value("Volume").Add(-8);         // [main/Settings < Volume = 72]
settings.Value("Fullscreen").Set(true);   // [main/Settings < Fullscreen = true]

// Autosave writes the changes; when closing the program save explicitly:
dnv.SaveAndClose();
```

---

## 🌐 Example – network transfer

### Send
```csharp
DNVFrame frame = new();
frame.main["Settings"].Value("Volume").Set(72);
byte[] payload = frame.SendToByte();

// or: send a part of an opened file
byte[] settingsPayload = dnv.main["Settings"].ExtractToFrame().SendToByte();
```

### Receive
```csharp
DNVFrame received = new(payload);

int? volume       = received.main["Settings"].Value("Volume").Get<int?>();   // null when not set
int  volumeOr30   = received.main["Settings"].Value("Volume").Get(30);       // 30 when not set
```

---

## 🐞 Debugging with DNV Viewer

`DNVViewer` opens `.dnv` files (tree, metadata, search, comparing versions) and shows frames that your program sends
to it while you debug. Nothing is intercepted — your code decides what to send:

```csharp
frame.SendToViewer("before send", channel: "NTLS");
frame.SendToViewer("server reply", channel: "NTLS", level: DNVLevel.Error);
container.SendToViewer("state after sync");          // a container is sent as the main of a new frame
```

- The methods are marked `[Conditional("DEBUG")]` — in Release builds the compiler removes the whole call.
- When DNV Viewer is not running (or not installed), the call only checks a flag and returns.
  `DNVViewerExtensions.Enabled = false` turns sending off in the current process (e.g. in tests).
- Caller file, line and method are added by the compiler; the viewer shows them next to each frame.
- Transport: a named pipe restricted to the current user. If the viewer cannot keep up, frames are dropped
  in the background and counted — your program never waits.

**Installer:** `dotnet build DNVViewer.Installer -c Release` → `DNVViewer.Installer/bin/Release/DNVViewer-Setup.msi`
(installs to `Program Files\Nylium\DNV Viewer`, registers `.dnv` in "Open with"). Viewer settings are stored in
`%AppData%\Nylium\DNVViewer`.

---

## 🚀 Use cases

- backend services
- password-protected configuration storage
- network state synchronization
- local persistence of application state
