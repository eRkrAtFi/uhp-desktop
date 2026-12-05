---
name: Bug report
about: Something in UHP Desktop or riscv-emu didn't work as expected
title: ""
labels: bug
---

**Version**
Which release/tag, or which commit if running from source?

**Windows version**
Settings > System > About > "Windows specification" (e.g. "Windows 11, 23H2").

**Steps to reproduce**
1.
2.
3.

**What happened**
What you saw, including the exact text of any error message.

**What you expected**
What should have happened instead.

**Log**
If UHP Desktop crashed or behaved unexpectedly, attach the matching file
from its `logs` folder:
- Default install: `%APPDATA%\UHP\logs\crash-*.log` (an older install
  may still have `%APPDATA%\QemuManager\logs\crash-*.log` instead)
- Portable install: the `data\logs` folder next to `UHP.Desktop.exe`

(the most recent file by timestamp is almost always the relevant one)
