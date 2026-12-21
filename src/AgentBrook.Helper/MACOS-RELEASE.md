# macOS 升级与隐私授权

麦克风等隐私授权由 macOS 管理。发布时保持 Bundle ID 为 `com.agentbrook.helper`，同一团队使用 Developer ID Application 签名，新版应满足旧版的 designated requirement（指定要求）。用户撤销授权、系统策略变化、控制新的自动化目标或新增权限时，系统仍可要求确认。

## 发布机

在 Mac 钥匙串中安装 Developer ID Application 证书及其私钥。在仓库根目录执行下列命令。只有一个有效的 Developer ID Application 身份时，构建脚本会自动选择。多个身份时，请将 `MAC_SIGN_IDENTITY` 设为目标证书的完整名称或指纹。

```sh
security find-identity -v -p codesigning
REQUIRE_MAC_SIGNING=1 zsh src/AgentBrook.Helper/build-mac-app.sh
```

发布流水线应保留 `REQUIRE_MAC_SIGNING=1`，这样缺少身份、使用临时签名或签名校验失败都会终止构建。未要求正式签名且无可用身份时，脚本会警告并使用临时签名，仅供本地开发。临时签名会随构建内容变化，无法保证授权延续。不要在安装后再次签名或改动包内文件。

脚本负责签名与校验，未自动执行 Apple 公证。面向外部分发时另行完成 Apple 要求的强化运行时配置、插件兼容性验证、公证及 Gatekeeper 验收。

## 从旧版迁移

旧更新器会在客户端重新做临时签名。首次迁移可退出旧版，直接用正式签名的完整应用替换原位置的应用，打开后按需授权一次。若已用旧更新器升级，检查已安装应用的签名。仍为临时签名时，可直接安装正式包，或用修复后的更新器安装下一版正式包。

## 真机回归

1. 在同一台 Mac 上保留两个连续版本的解压副本，检查签名和指定要求。下例中 OLD、NEW 指向两个完整的 .app 目录。
   ```sh
   codesign -dv --verbose=4 "$OLD"
   codesign -dv --verbose=4 "$NEW"
   requirement=$(codesign -dr - "$OLD" 2>&1 | sed -n 's/^designated => //p')
   test -n "$requirement" && codesign --verify --deep --strict -R="$requirement" "$NEW"
   ```
2. 从 Finder 打开正式版，使用一次语音输入并允许麦克风。通过应用更新到同团队签名的新版，复测语音并检查系统设置中的麦克风授权。请分别在 Apple Silicon 和 Intel 上测试。开发时直接执行 dotnet run，权限可能归属终端。
3. 手动拒绝麦克风后再次发起录音，应显示权限提示。移除输入设备时应提示检查设备。两种情况下文字对话均应可用。
4. 用正式版尝试安装损坏包、散文件包、临时签名包和其他团队的包，应在退出前拒绝。检验更新后的已安装副本仍带有原发布者签名。
