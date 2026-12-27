"""Local interactive login. Never send Apple account fields to a shell or terminal."""
from dataclasses import asdict
import json
import msvcrt
import os
from pathlib import Path
from queue import Empty, Queue
import sys
from threading import Thread
import tkinter as tk
from tkinter import messagebox, ttk

# pythonw launched from Explorer has no console. PyiCloud 2026.12.4 calls
# sys.stdout.isatty() at import time, even when interactive keyring use is off.
if sys.stdout is None:
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
sys.path.insert(0, str(Path(__file__).resolve().parent))
import probe
import vault


MESSAGES = {
    "login": "正在连接 Apple …",
    "code": "请在受信任设备上批准登录，再输入六位验证码。",
    "sms": "请查看 Apple 发来的短信，输入六位验证码。",
    "verify": "正在验证登录 …",
    "save": "正在用当前 Windows 用户的密钥保存会话 …",
    "restore": "正在用新的连接验证本机保存的会话 …",
    "lists": "正在读取个人清单。如果 Apple 询问网页访问，请在受信任设备上确认。",
    "query": "正在抽查提醒事项 …",
    "legacy_read": "未发现新版个人数据区，正在核对 Apple 提供的旧版提醒事项服务 …",
    "legacy_unavailable": "登录成功。未发现新版个人数据区，旧版服务也未返回可验证的数据。",
    "read": "已读到提醒事项，标题可解析。",
    "metadata": "已读到记录，尚未确认标题能正常解析。",
    "no_lists": "已经连接提醒事项服务，未发现个人清单。",
    "empty": "已查询个人清单，未找到可供验证的记录。",
    "no_zone": "未找到提醒事项数据区。请检查是否已在此账号启用新版 iCloud 提醒事项。",
    "cancelled": "已取消本次验证。",
    "denied": "Apple 未接受本次登录。请核对账户、密码和地区，不要连续重试。",
    "locked": "Apple 提示账户受限。请先在 Apple 官方页面处理。",
    "untrusted": "未获得可复用的受信任会话，未保存新凭证。",
    "expired": "本机会话未能恢复。请重新登录。",
    "region": "Apple 返回的账户地区与选择不符。请切换地区后再登录。",
    "identity": "服务器账户与保存的会话不匹配，已停止读取。",
    "duplicate": "两个地区登录到了同一个 Apple 账户，已停止读取。",
    "security_key": "此账号需要硬件安全密钥。此验证窗口仅支持六位验证码。",
    "challenge": "未能获取验证码。请检查受信任设备及 Apple 登录提示。",
    "legacy": "此窗口不支持旧式两步验证。",
    "bad_code": "Apple 未确认验证码。请重新登录并使用新的验证码。",
    "network": "未能连接 Apple。请检查网络连接后重试。",
    "terms": "请先在 Apple 官方页面查看新的条款。本程序不会代为接受。",
    "consent": "等待网页访问批准超时。请在受信任设备上核对后重试。",
    "unavailable": "该账户暂未提供提醒事项服务。",
    "access": "Apple 未授权读取。请检查 iCloud 网页访问和受信任设备提示。",
    "cloud": "提醒事项查询未完成，无法判断是否有记录。",
    "pagination": "服务器返回了重复或缺失的分页标识，已停止查询。",
    "api": "Apple 服务未完成请求，未验证读取能力。",
    "blocked": "请求超出本工具的只读访问范围，已拦截。",
    "storage": "无法安全存取本地会话。请检查当前 Windows 用户及目录权限。",
    "version": "PyiCloud 版本不匹配。请重新运行安装脚本。",
    "unexpected": "本次验证未完成。为保护隐私，不显示原始错误内容。",
}

BLUE, INK, MUTED = "#0758BC", "#15233A", "#475B72"
PAPER = "#F4F7FB"


def summary(result):
    text = MESSAGES[result.status]
    if result.status == "no_zone":
        if result.personal_zone is True:
            text = "登录成功。个人数据区存在，但清单查询未成功。"
        elif result.personal_zone is False:
            text = "登录成功。服务器未列出个人提醒事项数据区。"
            if result.shared_zones is True:
                text += "仅发现共享数据区。"
    if result.http:
        text += f" (HTTP {result.http})"
    if result.sampled:
        text = ("旧版服务  ·  " if result.backend == "legacy" else "CloudKit  ·  ") + text
        text += f"  抽查 {result.sampled} 条，已解析 {result.decoded} 条标题。"
    if result.saved:
        text += "\n" + ("会话已恢复" if result.restored else "本机有会话")
        text += "  ·  " + ("地区已核对" if result.country_verified else "地区未核实")
        if result.lists:
            text += f"  ·  发现 {result.lists} 个个人清单"
    return text


class Window:
    def __init__(self, root, *, recheck_saved=False):
        self.root = root
        self.busy = self.verifying = False
        self.events = Queue()
        self.answers = Queue()
        self.region = tk.StringVar(value="CN")
        self.results = {}
        self.remaining = [r for r in vault.REGIONS if recheck_saved and vault.session_file(r).is_file()]
        self.widgets = []
        root.title("iCloud 提醒事项 · 独立只读验证")
        root.configure(background=PAPER, padx=26, pady=20)
        root.resizable(False, False)
        root.option_add("*Font", ("Microsoft YaHei UI", 10))
        root.bind("<Return>", lambda _: self.submit())
        root.protocol("WM_DELETE_WINDOW", self.close)
        style = ttk.Style()
        style.theme_use("clam")
        style.configure("TButton", font=("Microsoft YaHei UI", 10), padding=(11, 7),
                        background="#E6EDF7", foreground=INK, borderwidth=0)
        style.map("TButton", background=[("active", "#D6E4F7")])
        style.configure("Primary.TButton", background=BLUE, foreground="white")
        style.map("Primary.TButton", background=[("disabled", "#8ca5c4"), ("active", "#084894")])
        style.configure("TRadiobutton", background="white", font=("Microsoft YaHei UI", 11))
        style.map("TRadiobutton", background=[("active", "white")])

        def label(parent, text, **attrs):
            widget = tk.Label(parent, text=text, bg=parent.cget("background"),
                              anchor="w", justify="left", **attrs)
            widget.pack(fill="x")
            return widget

        label(root, "iCloud 提醒事项", fg=INK, font=("Microsoft YaHei UI", 18, "bold"))
        label(root, "独立只读验证    /    PyiCloud  " + probe.PIN, fg=BLUE)
        panel = tk.Frame(root, bg="white", padx=18, pady=15)
        panel.pack(fill="x", pady=(15, 8))
        regions = tk.Frame(panel, bg="white")
        regions.pack(fill="x", pady=(0, 6))
        for key, title in vault.REGIONS.items():
            radio = ttk.Radiobutton(regions, text=title, value=key, variable=self.region,
                                    command=self.select)
            radio.pack(side="left", padx=(0, 24))
            self.widgets.append(radio)
        self.fields = tk.Frame(panel, bg="white")
        self.fields.pack(fill="x")
        self.inputs = []
        for prompt, mask in (("Apple 账户", ""), ("Apple 账户密码", "●"), ("六位验证码", "●")):
            row = tk.Frame(self.fields, bg="white")
            title = tk.Label(row, text=prompt, anchor="w", width=15, bg="white", fg=INK)
            title.pack(side="left")
            entry = ttk.Entry(row, width=38, show=mask, font=("Microsoft YaHei UI", 11),
                              exportselection=False)
            entry.pack(side="left", ipady=4, fill="x", expand=True)
            self.inputs.append(entry)
        self.user, self.password, self.code = self.inputs
        buttons = tk.Frame(panel, bg="white")
        buttons.pack(fill="x", pady=(12, 0))
        self.go = ttk.Button(buttons, style="Primary.TButton", command=self.submit)
        self.go.pack(side="left")
        self.reuse = ttk.Button(buttons, text="用已存会话验证", command=self.recheck)
        self.reuse.pack(side="left", padx=(8, 0))
        self.forget = ttk.Button(buttons, text="清除本机会话", command=self.remove)
        self.forget.pack(side="right")

        self.hint = label(root, "", fg=MUTED, height=2, wraplength=550)
        self.rows = {}
        for key, title in vault.REGIONS.items():
            label(root, title, fg=INK, font=("Microsoft YaHei UI", 10, "bold"))
            self.rows[key] = label(root, "", fg=MUTED, height=3, wraplength=550)
        label(root, "登录由本机 PyiCloud 通过 Apple 网页服务完成，可能触发双重认证。\n"
                    "优先读取 CloudKit，缺少新版数据区时检查旧版服务。旧版可能一次返回全部记录。\n"
                    "仅加密保存账号和登录会话。会话权限可能超出提醒事项，请仅在个人电脑使用。\n"
                    "不保存密码、验证码或提醒内容。不会修改清单，也不会连接 WindowsCalendar。",
              fg=MUTED, font=("Microsoft YaHei UI", 9))
        self.select()
        self.write_status()
        if self.remaining:
            self.next_saved()
        root.after(100, self.pump)

    def next_saved(self):
        self.region.set(self.remaining.pop(0))
        self.select()
        self.recheck()

    def select(self):
        self.busy = self.verifying = False
        for entry in self.inputs:
            entry.configure(state="normal")
            entry.delete(0, "end")
            entry.master.pack_forget()
        for entry in (self.user, self.password):
            entry.master.pack(fill="x", pady=4)
        for widget in self.widgets:
            widget.configure(state="normal")
        key = self.region.get()
        state = "normal" if vault.session_file(key).is_file() else "disabled"
        self.go.configure(text="登录并验证", state="normal")
        self.reuse.configure(state=state)
        self.forget.configure(state=state, text="清除本机会话", command=self.remove)
        for k, row in self.rows.items():
            if k not in self.results:
                row.configure(text="本机有已加密的会话，可直接验证。" if vault.session_file(k).is_file()
                              else "等待登录", fg=MUTED)
        self.hint.configure(text="选择账户地区，依次完成两次登录。请输入 Apple 账户的常用登录密码。")
        self.user.focus_set()

    def remove(self):
        key = self.region.get()
        if not self.busy and messagebox.askyesno("清除本机凭证",
                f"清除{vault.REGIONS[key]}的本机加密会话？此操作不会退出其他设备。", parent=self.root):
            try:
                vault.session_file(key).unlink(missing_ok=True)
                self.results.pop(key, None)
                self.write_status()
                self.select()
            except OSError:
                self.hint.configure(text=MESSAGES["storage"])

    def submit(self):
        if self.verifying:
            code = self.code.get().strip()
            if len(code) != 6 or not code.isascii() or not code.isdigit():
                self.hint.configure(text="请输入六位数字。")
                return
            self.answer(code)
        elif not self.busy:
            if not self.user.get().strip() or not self.password.get():
                self.hint.configure(text="请在本窗口中输入账号和密码。")
                return
            if vault.session_file(self.region.get()).exists() and not messagebox.askyesno(
                    "更新本机会话", "登录成功后会替换该地区已保存的会话。继续登录？", parent=self.root):
                return
            self.start((self.user.get().strip(), self.password.get()))

    def recheck(self):
        if not self.busy:
            self.start(None)

    def answer(self, value):
        self.verifying = False
        self.code.delete(0, "end")
        for w in (self.go, self.forget, self.code):
            w.configure(state="disabled")
        self.answers.put(value)

    def start(self, login):
        key = self.region.get()
        self.busy = True
        for entry in self.inputs:
            entry.delete(0, "end")
        for widget in [*self.widgets, *self.inputs, self.go, self.reuse, self.forget]:
            widget.configure(state="disabled")
        self.hint.configure(text="请在本机完成登录。无需向任何人发送账号、密码或验证码。" if login
                            else "正在使用本机会话验证，无需再次输入密码。")

        def worker(credentials):
            result = probe.run(key, credentials, self.answers.get,
                               lambda event: self.events.put((key, event, False)))
            self.events.put((key, result, True))

        Thread(target=worker, args=(login,), daemon=True).start()

    def pump(self):
        try:
            while True:
                key, result, final = self.events.get_nowait()
                self.results[key] = result
                color = "#136343" if result.status == "read" else ("#94430B" if final else BLUE)
                self.rows[key].configure(text=summary(result), fg=color)
                if result.status in ("code", "sms"):
                    self.verifying = True
                    for entry in (self.user, self.password):
                        entry.master.pack_forget()
                    self.code.master.pack(fill="x", pady=4)
                    self.code.configure(state="normal")
                    self.code.focus_set()
                    self.go.configure(text="确认验证码", state="normal")
                    self.forget.configure(text="取消登录", state="normal", command=lambda: self.answer(None))
                    self.hint.configure(text=MESSAGES[result.status])
                if final:
                    self.select()
                    other = "US" if key == "CN" else "CN"
                    if self.remaining:
                        self.next_saved()
                    elif all(r in self.results and self.results[r].status == "read" for r in vault.REGIONS):
                        self.hint.configure(text="两区均已读取成功。登录会话已分别加密保存，可以关闭此窗口。")
                    elif result.status == "read" and other not in self.results:
                        self.region.set(other)
                        self.select()
                        self.hint.configure(text=f"上一个账户已验证。请继续登录{vault.REGIONS[other]}账户。")
                self.write_status()
        except Empty:
            pass
        self.root.after(100, self.pump)

    def write_status(self):
        # Fixed result fields only. No raw exceptions, identifiers or reminder text.
        status = {k: asdict(v) for k, v in self.results.items()}
        try:
            vault.write_atomic(vault.HOME / "status.json", json.dumps(status).encode())
        except OSError:
            self.hint.configure(text=MESSAGES["storage"])

    def close(self):
        if not self.busy or messagebox.askyesno("退出验证", "中止当前操作并退出？已保存的会话会保留。",
                                                  parent=self.root):
            self.root.destroy()


if __name__ == "__main__":
    vault.HOME.mkdir(parents=True, exist_ok=True)
    with (vault.HOME / "instance.lock").open("a+b") as lock:
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError:
            messagebox.showinfo("iCloud 提醒事项", "已有验证窗口正在运行。")
        else:
            root = tk.Tk()
            Window(root, recheck_saved=sys.argv[1:] == ["--recheck-saved"])
            root.mainloop()
