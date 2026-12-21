# **eGPU Manager II for Windows**

A simple utility to solve stability issues with eGPU docks (like the Aoostar AG02 or others) on Windows, especially when the system enters sleep mode, standby, or the user session is locked.

This tool runs in the background and safely disables the eGPU device before these power state transitions occur, and re-enables it upon waking, preventing system freezes and crashes.

## **The Problem**

Many eGPU setups on Windows suffer from instability when the host computer attempts to enter a low-power state. This can happen when:

* The system goes to sleep/standby.  
* The display turns off after a period of inactivity.  
* The user locks their session (Win \+ L).

In these scenarios, the eGPU dock may not handle the power state transition correctly, leading to system hangs, freezes, or a "code 43" error in Device Manager upon resume, requiring a full reboot to fix.

## **Features**

* **Automatic Device Management**: Monitors system events for sleep, resume, session lock, and session unlock.  
* **Safe State Transitions**: Automatically disables the eGPU device before sleep/lock and re-enables it after resume/unlock.  
* **System Tray Icon**: Runs silently in the system tray with a visual indicator of its status (green for active, red for inactive).  
* **Simple UI**: A minimal interface to set the eGPU's InstanceId and view a real-time log of events.  
* **Persistent Configuration**: Remembers your InstanceId between sessions.  
* **Lightweight**: Built with C\# and Windows Forms, with minimal resource usage.
* **Auto Scan PCIID**: Search PCIID for eGPU parent. (II)
* **Persistent log**: Remembers your logs between sessions. (II)
* **Persistent PCIID**: Remembers your parent PCIID between sessions. (II)
* **Persistent windows size**: Keep windows size between launches. (II)
* **Show GFX information**: Display eGPU card information. (II) 
* **Run as a service**: Tool can be installed as Service from tray menu. (II) 

## **Command-Line Options**

The app supports command-line control for installation, service management, and admin elevation.

* `--service`, `-s` - Start the app in service mode.
* `--admin`, `-admin` - Restart the app with administrator privileges.
* `--enable`, `-e` - Enable automatic eGPU management on startup.
* `--disable`, `-d` - Disable automatic management.
* `--pciid <id>`, `-p <id>` - Supply the eGPU InstanceId directly on launch.
* `--status`, `-status` - Show the installed service status.
* `--install`, `-i` - Install the Windows service.
* `--uninstall`, `--remove`, `-u` - Uninstall the Windows service.
* `--start` - Start the installed Windows service.
* `--stop` - Stop the installed Windows service.
* `--detect` - List display adapters (internal/external) and show which eGPU would be selected automatically. Read-only.

> Auto-detection only selects a GPU attached through a hot-plug port (Thunderbolt / USB4). Integrated and internal GPUs are never selected, and an InstanceId that is already configured is never overwritten. For OCuLink docks, enter the InstanceId manually.

> Example: `eGPUManager.exe --admin --install` installs the service with elevation.

### **Prerequisites**

* Windows 10 or 11\.  
* **Visual Studio 2019 or later** (the [Community Edition](https://visualstudio.microsoft.com/vs/community/) is free). Make sure the **.NET desktop development** workload is installed.

### **Step 1: Find Your eGPU's InstanceId**

You need a unique identifier for your eGPU dock so the program knows which device to manage. **It is crucial to select the dock's root controller, not the GPU itself.** Here is the most reliable method:

1. Make sure your eGPU is connected and the external GPU is visible in Windows.  
2. Open **Device Manager** (right-click the Start Menu and select "Device Manager").  
3. Expand the **"Display adapters"** section. You should see both your internal and external GPU (e.g., NVIDIA GeForce RTX 4070).  
4. Right-click on your **external GPU**, select **Properties**, and go to the **Details** tab.  
5. From the "Property" dropdown menu, select **"Parent"**.  
6. The value shown in the box below is the InstanceId of the controller that the GPU is connected to. This is the ID you need. It will look something like PCI\\VEN\_174C\&DEV\_2461....  
7. **Right-click this value and copy it.** This is the ID you will paste into the eGPU Manager.

### **Step 2: Compile the Application**

1. Clone this repository or download the source code as a ZIP file.  
2. Open the .sln file in Visual Studio.  
3. Build the project by pressing F6 or selecting Build \> Build Solution from the menu. (If you encounter errors, see the Troubleshooting section below).  
4. The executable file (eGPUManager.exe) will be located in the bin\\Debug or bin\\Release folder inside the project directory.

### **Step 3: Run the Application**

1. **IMPORTANT**: The application needs to run with administrative privileges to manage hardware devices. Right-click on eGPUManager.exe and select **"Run as administrator"**.  
2. Paste the InstanceId you copied in Step 1 into the text box.  
3. Check the **"Enable Management"** box. The status icon in the system tray will turn green.  
4. You can now minimize the application window. It will continue running in the background.

### **Step 4: Package for delivery**

To create a distributable package, publish the app in Release mode.

```powershell
cd c:\Users\laurent\devel\eGPUmanager
dotnet publish -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true /p:EnableCompressionInSingleFile=true
```

This generates a standalone executable and supporting files in:

`bin\Release\net10.0-windows\win-x64\publish\`

For a smaller package that requires .NET to be installed on the target PC, omit `--self-contained true`.

### **Optional: create a NuGet package**

You can also generate a NuGet package from this project. Add package metadata to the project file, then run:

```powershell
dotnet pack -c Release
```

The generated package will appear in `nupkg\` or under `bin\Release\net10.0-windows\` depending on the project settings.

> Note: NuGet is typically used for libraries. A WinExe project can still be packed, but app distribution is usually better with `dotnet publish`.

## **Running as a Windows Service (Advanced)**n
For a truly "set it and forget it" solution, run eGPU Manager as a Windows Service. This keeps it running in the background even when no user is logged in.

### Installing the service

Use the command line with administrator rights:

```powershell
.\eGPUManager.exe --admin --install
```

Or install from the tray menu in the GUI.

The service is registered as `eGPUManager.exe --service --enable`, so it manages the eGPU like the tray app with management enabled:

* disables the eGPU when the session is locked or the system goes to sleep (only if it is connected),
* re-enables it on unlock / resume, with retries while the device re-enumerates,
* re-enables it when it is plugged back in while disabled.

The service runs as LocalSystem, so its settings (detected InstanceId, retry options) are separate from the tray app's. Its logs are in `C:\Windows\System32\config\systemprofile\AppData\Local\eGPUManager\logs`. A service installed by an older version (`--service` only) only detects the eGPU: uninstall and reinstall it to enable management.

### Starting and stopping the service

```powershell
.\eGPUManager.exe --admin --start
.\eGPUManager.exe --admin --stop
```

### Checking service status

```powershell
.\eGPUManager.exe --status
```

### Uninstalling the service

```powershell
.\eGPUManager.exe --admin --uninstall
```

Or use **Uninstall service** in the tray menu (shown only when the service is installed; the app must run as administrator).

You can also manage the installed service from the Windows Services panel (`services.msc`).

## **Troubleshooting**

### **Compilation Error: "'Properties' does not exist in the current context"**

If you see this error in Visual Studio's "Error List" when trying to build the project, it means the application's settings file hasn't been created yet.

**Solution:**

1. In the **Solution Explorer** panel on the right, find and double-click the **"Properties"** folder.  
2. Go to the **"Settings"** tab.  
3. You will see a message like "This project does not contain a default settings file. Click here to create one." **Click that link.**  
4. A grid will appear. Add a new setting with the following values:  
   * **Name**: DeviceInstanceId (must be exact)  
   * **Type**: string  
   * **Scope**: User  
   * **Value**: (leave blank)  
5. Press Ctrl \+ S to save the file.  
6. Build the project again (F6). The error should now be gone.

### **"Error 43" in Device Manager**

This tool is designed to prevent crashes during sleep/lock transitions. It is **not** a fix for an initial "Error 43" that appears when you first connect the eGPU. If your eGPU is not working correctly from the start, you must resolve that issue first. Common solutions include:

* Using Display Driver Uninstaller (DDU) to perform a clean reinstall of your GPU drivers.  
* Seeking specific workarounds for your laptop/eGPU model on communities like [egpu.io](https://egpu.io/).

Once your eGPU is recognized and works correctly, this tool will help maintain its stability.

## **How It Works**

The application uses the Microsoft.Win32.SystemEvents class in .NET to subscribe to native Windows system events:

* PowerModeChanged: Detects when the system is about to suspend (PowerModes.Suspend) or has just resumed (PowerModes.Resume).  
* SessionSwitch: Detects when the user session is locked (SessionSwitchReason.SessionLock) or unlocked (SessionSwitchReason.SessionUnlock).

When one of these events is triggered, the application calls the low-level Windows SetupAPI functions (via P/Invoke) to programmatically disable or enable the hardware device matching the provided InstanceId. This ensures the device is in a safe state before the transition occurs.