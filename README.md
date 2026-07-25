# 👵 SmartElderlyMonitoring — Edge AI Fainting & Fall Detection System

**ระบบเฝ้าระวังผู้สูงอายุล้มและหน้ามืดอัจฉประมวลผลบนบอร์ด Raspberry Pi 5 (Edge AI Standalone System)**

ระบบตรวจจับการหกล้มและการหมดสติ (Fainting/Syncope Collapse) สำหรับผู้สูงอายุในพื้นที่ปิด ประมวลผลแบบ Real-time บนอุปกรณ์ระดับขอบ (Raspberry Pi 5) ด้วยโมเดล **YOLOv8-pose ONNX** ควบคู่กับ **C# ASP.NET Core (.NET 10) Minimal API Backend** และการสื่อสารภาพวิดีโอแบบ Low-Latency โดยไม่ต้องพึ่งพาอินเทอร์เน็ตภายนอก (100% Offline Capability)

---

## 📐 สถาปัตยกรรมระบบ (System Architecture)

```mermaid
flowchart TD
    subgraph Edge Hardware ["Raspberry Pi 5 (Edge Box)"]
        A[RTSP Camera] -->|RTSP Stream| B[Python AI Worker Engine<br/>YOLOv8-pose ONNX @ 320x320]
        B -->|WebSocket Telemetry| C[C# ASP.NET Core .NET 10<br/>Minimal Web API Backend]
        B -->|HTTP Frame Push| C
        C -->|Kernel NAT 0ms Redirect| D[Web Dashboard UI<br/>Mobile / iPad / Desktop]
    end
    D -->|Config / Actions| C
    C -->|Restart / Systemd| B
```

---

## ⭐ จุดเด่นและสเปกเชิงวิศวกรรม (Engineering Highlights)

1. **High-Efficiency Computer Vision Pipeline:**
   - ใช้โมเดล **YOLOv8-pose (INT8 Quantized ONNX)** ประมวลผลที่เฟรมเรต **20 – 30 FPS** บนชิปประมวลผล Raspberry Pi 5
   - คำนวณพฤติกรรมการล้มและการหมดสติโดยใช้ Geometry Analysis ($V_{hip\_y}$, Torso Angle, Height Shrinkage Ratio) ร่วมกับ Motion Gating (MOG2) เพื่อประหยัดพลังงาน CPU
2. **Robust Dual-Layer Backend Architecture:**
   - **C# .NET 10 Minimal API Backend:** บริหารจัดการคอนฟิก ระบบแจ้งเตือน และ Static SPA Web Interface ด้วยความเสถียรระดับสูง
   - **Python Worker Isolation:** แยกส่วนประมวลผล AI ออกเป็นเธรด/โปรเซสอิสระ เชื่อมต่อสื่อสารผ่าน WebSocket & HTTP Stream
3. **100% Standalone Offline Deployment:**
   - Raspberry Pi 5 ทำหน้าที่เป็น Wi-Fi Access Point (`192.168.4.1`) ในตัวเอง อุปกรณ์มือถือและแท็บเล็ตสามารถเกาะ Wi-Fi เพื่อดูหน้าจอควบคุมได้ทันทีโดยไม่ต้องมีอินเทอร์เน็ต
   - ปรับแต่งความเร็วเครือข่ายพอร์ต 80 ด้วย **Linux Kernel NAT Redirect (`nftables`)** ตอบสนองหน้าเว็บรวดเร็ว 0ms Latency
4. **Auto-Recovery & Systemd Hardening:**
   - ควบคุมการทำงานผ่านบริการ `systemd` (`edge-ai-web.service` และ `edge-ai-inference.service`) พร้อมระบบ Auto-Restart เมื่อมีการบันทึกโมเดลหรือปรับแต่งการตั้งค่าใหม่จากหน้าเว็บ

---

## 📁 โครงสร้างไดเรกทอรี

```text
SmartElderlyMonitoring/
├── src/                      # C# ASP.NET Core (.NET 10) Web Backend Source Code
│   ├── Endpoints/            # Minimal API Routes (Config, Stream, System, Alerts)
│   ├── Services/             # SystemService, AlertService, LiveStreamCache
│   ├── wwwroot/              # Modern Responsive Glassmorphism Web SPA
│   └── Program.cs            # Entry Point & CORS / WebSockets Configuration
├── inference/                # Python Computer Vision & AI Worker Engine
│   ├── main.py               # Main Ingest, Pose Detection & Telemetry Worker
│   ├── behavior.py           # Fall Detection & Fainting State Machine Rules
│   └── tracker.py            # Person Centroid Tracker
└── README.md                 # เอกสารแนะนำโปรเจกต์
```

---

## 🚀 การติดตั้งและรันใช้งานบน Raspberry Pi 5

1. **เตรียมสภาพแวดล้อม (Prerequisites):**
   - Raspberry Pi OS (64-bit, Debian Bookworm)
   - .NET 10.0 Runtime (`aspnetcore-runtime-10.0`)
   - Python 3.11+ พร้อม `opencv-python`, `onnxruntime`, `websockets`

2. **คอมไพล์และรัน C# Web API:**
   ```bash
   cd src
   dotnet publish -c Release -r linux-arm64 --self-contained false -o /opt/edge-ai/web/current
   sudo systemctl restart edge-ai-web
   ```

3. **รัน Python AI Worker Engine:**
   ```bash
   cd inference
   python main.py
   ```

4. **การเข้าใช้งานหน้าควบคุม:**
   เชื่อมต่อ Wi-Fi ของบอร์ด Pi 5 แล้วเปิดเบราว์เซอร์เข้าที่ `http://192.168.4.1`

---

## 👨‍💻 พัฒนาโดย
**Thaworn Saengsawang (Taworn45X)**  
Computer Engineering Student @ RMUTI  
Focus: Backend Engineering, Computer Vision, Edge AI & Embedded Systems
