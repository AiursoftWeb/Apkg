# Apkg 打包格式参考

本文档描述两种 DSL 的完整语法：

- **`.aosproj`** — 声明一个包的内容、元信息与构建矩阵，由 `apkg` CLI 消费
- **`manifest.xml`**（v2/v3）— 嵌入 `.apkg` 归档内的分发清单，由 Apkg 服务器消费

---

## 一、`.aosproj` 格式

`.aosproj` 是 MSBuild 风格的 XML 文件，描述**如何把本地文件打成 `.deb`**。

### 最小示例

```xml
<Project Sdk="Aiursoft.Apkg.Sdk">
  <PropertyGroup>
    <!--
      PackageName   → deb 的包名，同时也是将来 apt install <name> 的名字。
                      只允许小写字母、数字、连字符（-）、加号（+）和点（.），
                      首字符必须为字母或数字，不允许下划线或大写。
                      正则：^[a-z0-9][a-z0-9\-+.]*$
    -->
    <PackageName>anduinos-logo</PackageName>

    <!--
      PackageVersion → 遵循 Debian 版本规范。
                       纯数字点分（1.0.0）是最常见形式。
    -->
    <PackageVersion>1.0.0</PackageVersion>

    <!--
      PackageAuthors → 填入 deb 的 Maintainer 字段。
                       格式：姓名 <email>
    -->
    <PackageAuthors>AnduinOS Team &lt;dev@anduinos.com&gt;</PackageAuthors>

    <!-- deb 的 Description 字段，一行简介 -->
    <PackageDescription>AnduinOS logo assets</PackageDescription>

    <!--
      TargetDistro → 目标发行版的字符串标识，自由命名。
                     必须与 Apkg 服务器上配置的仓库 Distro 字段一致。
                     例：anduinos、ubuntu、debian。
    -->
    <TargetDistro>anduinos</TargetDistro>

    <!--
      TargetSuites → 空格分隔的 suite 列表。
                     每个 suite 单独产出一个 .deb 文件。
                     例："resolute questing" 会产出两个 .deb。
    -->
    <TargetSuites>resolute</TargetSuites>

    <!--
      TargetArchitectures → 空格分隔的架构列表，或 "all" 表示架构无关。
                            "all" 适合纯脚本、字体、图标等不含二进制的包。
                            多架构示例："amd64 arm64"
    -->
    <TargetArchitectures>all</TargetArchitectures>

    <!--
      Component → APT 仓库中的组件分类，通常填 main。
                  其余合法值取决于服务器上仓库的 Components 配置。
    -->
    <Component>main</Component>
  </PropertyGroup>

  <ItemGroup>
    <!--
      IncludeFile → 把一个文件安装到系统指定路径。
      Include     = 相对于 .aosproj 所在目录的源文件路径。
      Target      = 安装后在系统里的绝对路径（含文件名）。
    -->
    <IncludeFile Include="logo.svg" Target="/usr/share/pixmaps/anduinos-logo.svg" />
  </ItemGroup>
</Project>
```

### 构建原料 BuildSource / BuildInput

构建原料独立于 `UpstreamPackage`：只下载指定 deb 并提取数据，不继承
Depends、维护脚本或包身份，也不自动把原料并入最终 deb。

```xml
<ItemGroup>
  <BuildSource Name="ubuntu" Url="https://ports.ubuntu.com/ubuntu-ports"
               Suites="$(Suite) $(Suite)-updates $(Suite)-security"
               Components="main" SignedBy="keys/ubuntu-archive-keyring.gpg"
               Condition="'$(Arch)' == 'arm64'" />
  <BuildSource Name="ubuntu" Url="https://archive.ubuntu.com/ubuntu"
               Suites="$(Suite) $(Suite)-updates"
               Components="main" SignedBy="keys/ubuntu-archive-keyring.gpg"
               Condition="'$(Arch)' == 'amd64'" />
  <BuildSource Name="security" Url="https://security.ubuntu.com/ubuntu"
               Suites="$(Suite)-security"
               Components="main" SignedBy="keys/ubuntu-archive-keyring.gpg"
               Condition="'$(Arch)' == 'amd64'" />

  <BuildInput Include="grub-common" Sources="ubuntu" Arch="$(Arch)"
              Condition="'$(Arch)' == 'arm64'" />
  <BuildInput Include="grub-common" Sources="ubuntu security" Arch="$(Arch)"
              Condition="'$(Arch)' == 'amd64'" />
  <BuildInput Include="grub-efi-arm64-bin" Sources="ubuntu" Arch="arm64"
              Condition="'$(Arch)' == 'arm64'" />
  <BuildInput Include="grub-pc-bin" Sources="ubuntu security" Arch="amd64"
              Condition="'$(Arch)' == 'amd64'" />
  <PrebuildCommand Run="bash build.sh" />
</ItemGroup>
```

这个示例展示来源与架构条件，不是完整的 GRUB 原料列表。

| 声明 | 必填属性 | 可选属性 |
|---|---|---|
| `BuildSource` | `Name`, `Url`, `Suites`, `Components`, `SignedBy` | `Condition` |
| `BuildInput` | `Include`（包名）, `Sources`, `Arch` | `Id`, `Condition` |

`Suites`、`Components`、`Sources` 使用空格或逗号分隔。`SignedBy` 相对项目目录，
也可指定绝对路径。调用者提供可信 keyring；fetch 不从下载包的仓库自动获取信任密钥。
来源必须是 HTTP(S) 仓库，当前不支持 flat repository 或 `file://`。
每个目标中，启用的来源 `Name` 必须唯一；同名条件分支不能同时匹配。
原料的每个 `Sources` 引用都必须在该目标中启用。

支持 `$(Distro)`、`$(Suite)`、`$(SuiteShortName)`、`$(Arch)`、`$(Architecture)`、`$(Component)` 展开；
未知变量报错。`UpstreamSuiteMapping` 不应用于构建原料，来源 suite 应显式声明。
条件写在具体项上；不支持 `ItemGroup Condition`，未知属性也会报错。

如果构建目标叫 `resolute-addon`、上游 Ubuntu suite 叫 `resolute`，复用已有的
`SuiteShortNameMap`，在来源字段中显式使用 `$(SuiteShortName)`：

```xml
<PropertyGroup>
  <TargetSuites>resolute-addon</TargetSuites>
  <SuiteShortNameMap>resolute-addon=resolute</SuiteShortNameMap>
</PropertyGroup>
<ItemGroup>
  <BuildSource Name="ubuntu" Url="https://ports.ubuntu.com/ubuntu-ports"
               Suites="$(SuiteShortName) $(SuiteShortName)-updates $(SuiteShortName)-security"
               Components="main" SignedBy="keys/ubuntu-archive-keyring.gpg" />
  <BuildInput Include="grub-efi-arm64-bin" Sources="ubuntu" Arch="arm64" />
</ItemGroup>
```

`$(Suite)` 和条件中的目标 suite 仍为 `resolute-addon`，输出目录也保留完整目标名；
上述来源查询 `resolute`、`resolute-updates`、`resolute-security`。
`$(SuiteShortName)` 在构建原料中复用版本号的映射规则：映射键不区分大小写，
未设置映射或目标没有对应条目时回退为完整 suite 名，不自动裁剪 `-addon`。

`Id` 未设置时使用展开后的包名，决定稳定的输出子目录。同一个包需要多个架构时，
请指定不同 `Id`，并显式指定每份原料的架构和对应仓库，例如：

```xml
<BuildSource Name="host" Url="https://archive.ubuntu.com/ubuntu"
             Suites="$(Suite) $(Suite)-updates" Components="main"
             SignedBy="keys/ubuntu-archive-keyring.gpg" />
<BuildSource Name="host-security" Url="https://security.ubuntu.com/ubuntu"
             Suites="$(Suite)-security" Components="main"
             SignedBy="keys/ubuntu-archive-keyring.gpg" />
<BuildInput Include="grub-common" Id="host-tools"
            Sources="host host-security" Arch="amd64" />
```

这不会推断运行 apkg 的机器架构，也不会保证下载的工具在宿主机上可运行。
GRUB 工具/模块的版本兼容、工具运行时依赖和 EFI 实际启动仍由构建脚本验证。

构建在预构建命令前准备全部原料，目录为
`obj/inputs/<distro>/<suite>/<arch>/`，通过 `APKG_INPUTS_DIR` 传递：

```text
manifest.json
debs/<id>/<package>_<version>_<arch>.deb
extracted/<id>/usr/...
```

脚本显式选择最终要打包的文件，例如：

```sh
mkdir -p "$APKG_STAGE_DIR/usr/share/my-package"
cp "$APKG_INPUTS_DIR/extracted/host-tools/usr/bin/grub-mkimage" \
   "$APKG_STAGE_DIR/usr/share/my-package/grub-mkimage"
```

`manifest.json` 包含格式标识与 `Inputs` 数组。每项记录 `Id`、`Package`、`Version`、
`Architecture`、`RequestedArchitecture`、`Repository`、`Suite`、`Component`、`Sha256`、
`DebPath`、`ExtractedPath`；路径相对原料目录。它记录本次解析结果，不是锁定文件。

独立使用 CLI：

```bash
apkg fetch --package grub-common --package grub2-common \
  --repository https://ports.ubuntu.com/ubuntu-ports \
  --suite resolute --suite resolute-updates --suite resolute-security \
  --component main --arch arm64 --signed-by ./keys/ubuntu-archive-keyring.gpg \
  --output ./inputs --extract

apkg fetch --path . --distro ubuntu --suite resolute --arch arm64 \
  --output ./inputs --extract
```

独立命令必须指定 `--arch` 和 `--output`，项目模式还必须指定 `--distro` 和恰好一个
`--suite`。不带 `--extract` 时只下载 deb 并记录清单。位置参数简写仅支持命令后、
第一个选项前的包名；其他位置使用可重复的 `--package`。

多仓库可使用显式 deb822 文件，来源之间不做隐式笛卡尔组合：

```text
Types: deb
URIs: https://archive.ubuntu.com/ubuntu
Suites: resolute resolute-updates
Components: main
Signed-By: keys/ubuntu-archive-keyring.gpg

Types: deb
URIs: https://security.ubuntu.com/ubuntu
Suites: resolute-security
Components: main
Signed-By: keys/ubuntu-archive-keyring.gpg
```

```bash
apkg fetch grub-common --sources ./ubuntu.sources \
  --arch amd64 --output ./inputs --extract
```

`Signed-By` 相对 `.sources` 文件。支持字段为 `Types`（必须为 `deb`）、`URIs`、
`Suites`、`Components`、`Signed-By`（单个本地 keyring 路径）、`Architectures` 和
`Enabled`。若声明 `Architectures`，必须包含请求架构；`Enabled: no` 跳过该段。
不支持的字段、内联密钥或缺失字段均报错；不读取宿主 `/etc/apt`。
`--sources` 与直接指定 URL/suite/component/keyring 的参数互斥。

每次调用重新获取并验证仓库索引，同一索引在本次调用中复用。所有声明来源均查询成功后，
按 Debian 版本规则选出最新候选，也接受索引中的 `Architecture: all` 包。
同版本同架构但哈希冲突会报错。不会自动增加 updates/security 或递归下载 Depends。
有效缓存 deb 在重新校验 SHA256 后复用；提取目录每次重建，避免保留脚本改过的原料。
签名、索引哈希、deb 哈希、来源读取、缺包、解包任一步失败，均不启动预构建命令。
全部成功后才替换输出目录，失败保留上一次完整结果；非空且不属于 fetch 的目录会被拒绝。
输出目录是专用的生成物目录，不应手工存放需要保留的文件。并发写同一目录会报错。

### PropertyGroup 字段

| 字段 | 必填 | 说明 |
|------|------|------|
| `PackageName` | ✅ | deb 包名，正则 `^[a-z0-9][a-z0-9\-+.]*$`（小写字母、数字、`-`、`+`、`.`，首字符须为字母或数字） |
| `PackageVersion` | ✅ | 版本号，遵循 Debian 版本规范（如 `1.0.0`）。支持 `$(UpstreamVersion)` 变量自动从上游 .deb 的 Version 字段派生，如 `$(UpstreamVersion)-anduinos` |
| `PackageDescription` | ✅ | 包的单行简介 |
| `TargetSuites` | ✅ | 空格分隔的 suite 列表（如 `resolute questing`），每个 suite 产出一个 `.deb` |
| `PackageAuthors` | ⚠️ | 默认 Maintainer，可被 `Maintainer` 字段覆盖。lint Warning 但 `Maintainer` 可替代 |
| `TargetDistro` | ⚠️ | 发行版标识（如 `anduinos`、`ubuntu`）。lint Warning，构建全部 target 时硬依赖，单次 build 默认 `"ubuntu"` |
| `TargetArchitectures` | ⚠️ | 空格分隔的架构列表（如 `amd64 arm64`），或 `all` 表示架构无关。lint Warning，构建全部 target 时硬依赖 |
| `Component` | — | APT 组件，默认为 `main` |
| `PackageHomepage` | — | 项目主页 URL |
| `RepositoryUrl` | — | 源码仓库 URL（如 GitHub 链接）。传递至 manifest 和 ApkgPackage，供 Web UI 展示。不进 DEBIAN/control |
| `LicenseType` | — | SPDX 标识符，如 `MIT`、`GPL-2.0` |
| `LicenseFile` | — | 许可证文件相对路径 |
| `PackageTags` | — | 逗号分隔的包标签。目前保留为未来使用，暂无后端路由支持 |
| `AppStreamDeveloperName` | — | 自动生成 AppStream Metainfo 时使用的开发者名称；未设置时回退到 `PackageAuthors` |
| `AppStreamMetadataLicense` | — | AppStream 元数据本身的许可证，默认 `CC0-1.0`。它不改变应用的 `LicenseType` |
| `Maintainer` | — | 覆盖 `PackageAuthors` 作为 deb 的 `Maintainer` 字段 |
| `Provides` | — | deb `Provides` 字段，声明此包提供哪些虚包 |
| `Conflicts` | — | deb `Conflicts` 字段，声明与哪些包冲突 |
| `Replaces` | — | deb `Replaces` 字段，声明此包替换哪些旧包 |
| `Breaks` | — | deb `Breaks` 字段，声明此包会破坏哪些其他包的特定版本。本地优先，未填时回退到上游值。仅在需要阻断旧版本兼容时才需填写 |
| `Recommends` | — | deb `Recommends` 字段，声明强烈推荐但非必须的软件包（`apt install` 默认安装，`apt remove` 时不会破坏依赖） |
| `Suggests` | — | deb `Suggests` 字段，声明可选的锦上添花软件包（`apt` 不自动安装，仅作提示） |
| `Section` | — | deb `Section` 字段（如 `utils`, `admin`, `editors`）。三级回退：本地 → 上游 → Debian 标准默认 `"utils"`。影响 APT 分类搜索 |
| `Priority` | — | deb `Priority` 字段（如 `optional`, `required`, `important`）。三级回退：本地 → 上游 → Debian 标准默认 `"optional"`。通常保持默认即可 |
| `DependencyCheckSource` | — | ItemGroup 元素，声明一个用于验证依赖是否存在的 APT 仓库源。支持配置多个源，任一源命中即通过（union 语义）。属性：`Url`（必填，APT 服务器 base URL）、`SuiteMap`（可选，目标 suite → 检查 suite 映射）、`Condition`（可选，MSBuild 风格条件过滤）。**不配置任何源则跳过依赖检查**。详见 [§依赖验证](#依赖验证) |
| `SuiteShortNameMap` | — | 将目标 suite 名映射为短名，供版本号和构建原料声明中的 `$(SuiteShortName)` 使用。格式与 `UpstreamSuiteMapping` 相同：空格/逗号分隔的 `target=short` 对（如 `noble-addon=noble questing-addon=questing`）。若留空或目标未匹配则 `$(SuiteShortName)` 回退为完整 suite 名 |
| `UpstreamUrl` | ⚠️ | 上游 APT 仓库的 base URL（如 `https://mirror.aiursoft.com/ubuntu`）。设置 `UpstreamPackage` 时必填。**支持多条声明**，通过 `Condition` 属性区分架构，实现多架构上游源路由（如 amd64 → archive，arm64 → ports）。也支持 `$(Arch)` 等变量解析 |
| `UpstreamDistro` | ⚠️ | 上游仓库的发行版标识（如 `ubuntu`）。设置 `UpstreamPackage` 时必填 |
| `UpstreamPackage` | — | 上游 .deb 的包名（如 `base-files`）。一旦设置，触发上游派生模式 |
| `UpstreamSuite` | ⚠️ | 上游 suite（如 `$(Suite)` 表示与构建 suite 同名）。设置 `UpstreamPackage` 时必填 |
| `UpstreamSuiteMapping` | — | 输出 suite → 上游 suite 的映射表。格式：`out1=up1, out2=up2`。当 `UpstreamSuite` 解析后的值命中了映射的 key，则替换为对应的上游 suite |
| `UpstreamComponent` | — | 上游 APT 组件，默认为 `main`。支持 `$(Suite)` 等变量 |
| `UpstreamArch` | — | 上游包架构，默认为 `all`。支持 `$(Arch)` 等变量，构建时自动替换为当前目标架构（如 `amd64`、`arm64`），实现多架构上游派生 |
| `UpstreamSignedBy` | — | 上游 APT 仓库的 GPG 公钥文件路径（相对于 .aosproj 所在目录，支持 `.gpg` 二进制与 `.asc` ASCII-armored 格式）。设置后，`Aiursoft.AptClient` 调用 `gpgv` 用该公钥校验上游 `InRelease` 签名并提取已签名明文；未设置时 `file://` 本地目录跳过签名验证，远程 HTTP/HTTPS URL 使用系统 APT 信任库（`/etc/apt/trusted.gpg` 与 `/etc/apt/trusted.gpg.d/`）严格验签，若无匹配信任密钥或验签失败则直接报错中止（fail-closed）。详见 [§上游派生-GPG 签名验证](#上游派生gpg-签名验证) |
| `SuppressUpstreamScripts` | — | 设为 `true` 时，不继承上游包的 maintainer scripts（preinst/postinst/prerm/postrm），仅继承其数据载荷。适用于仅需上游文件但需完全自控安装脚本的场景。默认为 `false` |
| `SuppressUpstreamDependencies` | — | 空格/逗号分隔的上游包名列表，在合并本地依赖前从上游继承的 `Depends` 中移除。例如 `"ubuntu-pro-client ubuntu-advantage-desktop-daemon"`。移除时仅匹配基础包名（忽略版本约束），大小写不敏感 |
| `AutoConvertUpstreamExactVersions` | — | 设为 `true`（默认值）时，自动将从上游继承的严格版本锁定（`= version`）转换为大于等于（`>= version`）。适用于 `Depends`、`Recommends` 和 `Suggests` 字段。这能解决因为上游包安全更新导致严格版本锁定的包阻断系统级更新的问题。设为 `false` 可保留上游的严格绑定 |

### 上游派生（UpstreamSource）

当 `.aosproj` 设置了 `<UpstreamPackage>` 时，`apkg build` 进入**上游派生模式**——不从零构建，而是从一个已存在的 `.deb` 派生：

1. **下载与验签**：通过内置 `Aiursoft.AptClient` 从 `UpstreamUrl` 的 `UpstreamSuite` 拉取并经 `gpgv` 验签 `InRelease`、校验哈希后下载 `UpstreamPackage`
2. **解包**：用 `dpkg-deb -x` 提取上游数据到暂存区，用 `dpkg-deb -e` 提取控制文件
3. **PrebuildCommand**：执行预构建命令（此时可对上游文件执行 `sed` 等操作）
4. **合并**：本地条目（`IncludeFile`、`IncludeScript`、`IncludeFolder`）覆盖到暂存区
5. **合并 control 字段**：
   - **Version**：若 `PackageVersion` 包含 `$(UpstreamVersion)`，则替换为上游的实际版本号（如 `13.1ubuntu1`）。这使得派生包的版本自动跟随上游
   - `Depends`、`Recommends`、`Suggests`：默认情况下，继承自上游控制文件中的严格版本锁定（`= version`）会自动转换为松散的（`>= version`），由 `AutoConvertUpstreamExactVersions` 控制。
   - `Depends`：上游依赖在前，本地 `Dependency` 附录在后。以基础包名去重（如上游有 `libc6 (>= 2.34)` 而本地声明 `libc6`，保留上游版本）。设置 `SuppressUpstreamDependencies` 可在合并前按包名移除上游依赖
   - `Provides`、`Conflicts`、`Replaces`、`Breaks`、`Recommends`、`Suggests`：本地优先，未填时回退到上游值
   - `Homepage`：本地优先，未填时回退到上游值
   - `Section`、`Priority`：三级回退 — 本地优先，未填时回退到上游值，上游也没有时使用 Debian 标准默认值（`"utils"` / `"optional"`）
6. **链式 maintainer scripts**：上游 `preinst`/`postinst`/`prerm`/`postrm`（去除 shebang）→ 本地脚本 → systemd 自动脚本，按序追加。设置 `<SuppressUpstreamScripts>true</SuppressUpstreamScripts>` 可跳过上游脚本，仅保留本地脚本和 systemd 自动脚本

这是 AnduinOS 替换 Ubuntu `base-files`（`Essential: yes`）等基础包的推荐模式：通过 APT pinning 设置 `Pin-Priority: 1001`，让 AnduinOS 的派生包覆盖 Ubuntu 原包，同时保持一切兼容。

**`base-files` 示例：**

```xml
<Project Sdk="Aiursoft.Apkg.Sdk">
  <PropertyGroup>
    <PackageName>base-files</PackageName>
    <PackageVersion>$(UpstreamVersion)-anduinos</PackageVersion>
    <PackageDescription>AnduinOS base files (derived from Ubuntu)</PackageDescription>
    <Maintainer>AnduinOS Team &lt;dev@anduinos.com&gt;</Maintainer>
    <TargetDistro>anduinos</TargetDistro>
    <TargetSuites>resolute questing</TargetSuites>
    <TargetArchitectures>amd64 arm64</TargetArchitectures>

    <!-- 上游派生：从上游 Ubuntu 镜像下载 base-files .deb 并在此基础上叠加本地文件 -->
    <!-- 如需固定第三方/非系统信任库公钥，请补充 <UpstreamSignedBy>keys/upstream-keyring.gpg</UpstreamSignedBy> -->
    <UpstreamUrl Condition="'$(Arch)' == 'amd64'">https://archive.ubuntu.com/ubuntu</UpstreamUrl>
    <UpstreamUrl Condition="'$(Arch)' == 'arm64'">https://ports.ubuntu.com</UpstreamUrl>
    <UpstreamDistro>ubuntu</UpstreamDistro>
    <UpstreamPackage>base-files</UpstreamPackage>
    <UpstreamSuite>$(Suite)</UpstreamSuite>
    <UpstreamComponent>main</UpstreamComponent>
    <UpstreamArch>$(Arch)</UpstreamArch>
  </PropertyGroup>

  <!-- 覆盖上游文件：用 AnduinOS 定制的 /etc/issue, /etc/os-release 等替换上游文件 -->
  <ItemGroup>
    <IncludeFile Include="deploy/issue" Target="/etc/issue" />
    <IncludeFile Include="deploy/os-release" Target="/etc/os-release" />
    <IncludeFile Include="deploy/lsb-release" Target="/etc/lsb-release" />
  </ItemGroup>
</Project>
```

`$(Suite)` 变量会在构建时解析为 `resolute`、`questing` 等，实现同一 `.aosproj` 从不同上游 suite 下载对应版本。`$(Arch)` 同理——在 `UpstreamArch` 中使用 `$(Arch)` 时，构建 amd64 target 会从上游下载 amd64 包，构建 arm64 target 会下载 arm64 包，实现单一 `.aosproj` 的多架构上游派生。

**多架构上游源路由**：Ubuntu 的 amd64 包在 `archive.ubuntu.com`，arm64 包在 `ports.ubuntu.com`——两个域互不包含对方架构。通过声明多条带 `Condition` 的 `<UpstreamUrl>`，构建时根据当前目标架构自动选择正确的上游源。Condition 采用 first-match 语义：找到第一个满足条件的即停止，未声明 Condition 的条目作为默认 fallback。

#### arch 限定符与多架构污染防护

上游下载使用隔离的 `apt-get update` + `apt-get download`。当**构建主机**通过 `dpkg --add-architecture` 注册了外部架构（例如 amd64 主机注册了 arm64 以便交叉编译），apt 默认会为**所有已注册架构**拉取 Package 索引。对于只托管单一架构的上游镜像（如 `archive.ubuntu.com` 没有 arm64），这会导致 `binary-arm64/Packages` 返回 404，构建失败。

Apkg **自动**在临时 apt source 上附加 `[arch=<构建目标架构>]` 限定符，阻止 apt 拉取外部架构索引。此行为对 `.aosproj` 开发者完全透明——无需任何配置。

**设计要点**（v10.0.31+）：

- 限定符始终使用**构建目标架构**（即 `TargetArchitectures` 中当前正在构建的 arch），而非 `UpstreamArch`。即便上游包为 `all` 架构，仍会附加 `[arch=amd64]` 或 `[arch=arm64]`
- `binary-all` 包始终被合并到每个架构的 Package 索引中（Debian 标准约定），因此用构建目标架构限定**不会**阻止下载 `Architecture: all` 的上游包
- 此机制与 `UpstreamArch` 变量解析完全解耦：`UpstreamArch` 决定下载**哪个 .deb**，`[arch=...]` 只决定拉取**哪些索引**

`$(UpstreamVersion)` 变量仅在 `<PackageVersion>` 中可用。构建时，Apkg 从下载的上游 `.deb` 控制文件中读取 `Version` 字段并替换该占位符。例如 `<PackageVersion>$(UpstreamVersion)-anduinos</PackageVersion>` 对 noble suite（上游版本为 `13ubuntu10`）会生成 `13ubuntu10-anduinos`，对 questing suite（上游版本为 `14ubuntu3`）会生成 `14ubuntu3-anduinos`。

当输出 suite 名与上游 suite 名不同时，可通过 `<UpstreamSuiteMapping>` 建立映射。典型场景：AnduinOS 的 addon 仓库使用 `questing-addon` 等独立 suite（避免与 Official 仓库的 `questing` 冲突），但上游包仍需从 Ubuntu 的 `questing` 下载：

```xml
<PropertyGroup>
  <TargetSuites>noble-addon questing-addon resolute-addon</TargetSuites>
  <UpstreamSuite>$(Suite)</UpstreamSuite>
  <UpstreamSuiteMapping>noble-addon=noble, questing-addon=questing, resolute-addon=resolute</UpstreamSuiteMapping>
</PropertyGroup>
```

构建时，`$(Suite)` 先展开为 `noble-addon`，然后通过映射表查找到上游 suite `noble`，最终从 Ubuntu 的 `noble` 下载原包。不设映射时行为不变——解析后的 suite 直接用于上游下载。

#### GPG 签名验证

从远程 HTTP/HTTPS 上游 APT 仓库下载包时，`DebBuilder` 会通过 `Aiursoft.AptClient` 调用 `gpgv` 对上游 `InRelease` 进行强制签名验证，并仅从 `gpgv --output` 提取的已验签名明文中解析文件哈希（绝不静默跳过验签）。对于第三方仓库或在未预装目标公钥的构建容器中，应通过 `UpstreamSignedBy` 显式提供项目自带公钥：

```xml
<PropertyGroup>
  <!-- 指向项目仓库中的 GPG 公钥文件（支持 .gpg 与 .asc），相对于 .aosproj 所在目录 -->
  <UpstreamSignedBy>keys/anduinos-archive-keyring.gpg</UpstreamSignedBy>
</PropertyGroup>
```

**优先级与 fail-closed 行为**（从高到低）：

| 配置 | 校验机制 | 说明 |
|------|---------|------|
| `UpstreamSignedBy` 已设置 | `gpgv --keyring <project-keyring>` | 仅信任项目指定的公钥（`.asc` 自动 dearmor），校验上游 `InRelease` 签名并提取已签名明文；文件不存在或验签失败时直接报错中止 |
| `UpstreamSignedBy` 未设置，`UpstreamUrl` 为 `file://` | 本地目录读取 | 本地文件仓库，跳过 GPG 签名验证 |
| `UpstreamSignedBy` 未设置，`UpstreamUrl` 为远程 URL | `gpgv` + 系统 APT 信任库 | 使用宿主机的 `/etc/apt/trusted.gpg` 与 `/etc/apt/trusted.gpg.d/*.gpg\|*.asc` 验证 `InRelease`；若系统信任库为空或签名不匹配则**立即失败（fail-closed）**，绝不回退为不安全模式 |

**文件要求**：
- 公钥文件必须是有效的 GPG keyring 格式（可用 `gpg --export --armor` 导出）
- 文件必须提交到项目仓库中（`.aosproj` 同级或子目录）
- 构建时会检查文件是否存在，不存在则抛出 `InvalidOperationException`
- 文件名会被保留复制到临时目录，不会修改

**与 PrebuildCommand 的协作**：如果公钥文件由 `PrebuildCommand` 动态生成，lint 阶段仅发出 Warning（不阻止构建）。构建时会做硬错误检查——文件缺失则中止。

#### 依赖验证

`apkg lint` 会联网验证所有适用于当前构建目标的 `<Dependency>` 和
`<Recommend>` 声明中的包名是否在配置的 APT 源中真实存在。校验会遍历
`TargetSuites × TargetArchitectures` 完整矩阵，并在每个 suite/architecture
上下文中计算依赖与验证源的 `Condition`。通过 `<DependencyCheckSource>`
ItemGroup 元素配置一个或多个验证源，**union 语义**——包只要在任意一个源中
存在就通过验证。

```xml
<ItemGroup>
  <!-- 源 1: Ubuntu 官方镜像 — 验证标准 Ubuntu 包 -->
  <DependencyCheckSource
      Url="https://archive.ubuntu.com/ubuntu"
      SuiteMap="noble-addon=noble questing-addon=questing resolute-addon=resolute" />

  <!-- 源 2: AnduinOS 私有仓库 — 验证 AnduinOS 定制包 -->
  <DependencyCheckSource
      Url="https://apkg-dev.aiursoft.com/artifacts/anduinos"
      SuiteMap="noble-addon=noble-addon questing-addon=questing-addon resolute-addon=resolute-addon" />
</ItemGroup>
```

**属性说明**：
| 属性 | 必填 | 说明 |
|------|------|------|
| `Url` | 是 | APT 仓库 base URL（如 `https://archive.ubuntu.com/ubuntu`） |
| `SuiteMap` | 否 | 目标 suite → 检查 suite 映射，格式与 `UpstreamSuiteMapping` 相同。不设时直接使用目标 suite 名查询 |
| `Condition` | 否 | MSBuild 风格条件。仅当条件为真时才使用该源（如 `'$(Suite)' != 'jammy'`） |

**行为**：
- 不配置任何 `DependencyCheckSource` 则**跳过依赖验证**（opt-out）
- 每个 suite/architecture 组合只检查其 `Condition` 为真的依赖，并查询对应的 `binary-<arch>` 索引
- `TargetArchitectures=all` 使用 `binary-amd64` 作为索引入口；APT 会将 `Architecture: all` 包合并到具体架构索引
- 任一条目中的任一备选包名（`|` 分隔）在任一源中存在即认为通过
- 版本约束（如 `gnome-shell (>= 46~)`）会被自动剥离，仅验证包名
- 网络错误 per-source 产生 Warning，不会阻止验证继续或构建中止
- `Provides` 字段也会被检查（通过 APT Packages.gz 中的 Provides 行）

`apkg lint` 可单独执行，也由 `apkg build` 在构建前自动调用。Error 级别问题会中止构建，Warning 仅打印提示。以下是它检查的全部规则：

| 规则 | 级别 |
|------|------|
| `PackageName`、`PackageVersion`、`PackageDescription`、`TargetSuites` 必须设置 | **Error** |
| `PackageName` 必须匹配 `^[a-z0-9][a-z0-9\-+.]*$` | **Error** |
| 所有条目的 `Target=` 不能为空 | **Error** |
| 所有条目的 `Include=`（`Source`）不能为空 | **Error** |
| `Condition` 表达式必须能被解析 | **Error** |
| `Maintainer` 与 `PackageAuthors` 至少填一个 | Warning |
| `UpstreamPackage` 设置时必须同时设置 `UpstreamUrl`、`UpstreamDistro`、`UpstreamSuite` | **Error** |
| `UpstreamPackage` 设置时 `UpstreamComponent` 未填（默认 `main`） | Warning |
| `UpstreamPackage` 设置时 `UpstreamArch` 未填（默认 `all`） | Warning |
| `UpstreamSuiteMapping` 中输出 suite 未在 `TargetSuites` 中声明 | Warning |
| `UpstreamSuiteMapping` 中上游 suite 为空 | **Error** |
| `TargetSuites` 中某 suite 未出现在 `UpstreamSuiteMapping` 中 | Warning |
| `TargetDistro` 未设（构建全部 target 时必须，默认回退 `ubuntu`） | Warning |
| `TargetArchitectures` 未设（构建全部 target 时必须） | Warning |
| `UpstreamSignedBy` 指向的公钥文件不存在（可能由 PrebuildCommand 生成，仅提示） | Warning |
| `<DependencyCheckSource>` Url 为空 | **Error** |
| `<DependencyCheckSource>` 未设 SuiteMap（suite 名将原样使用） | Warning |
| `DependencyCheckSource` Condition 语法无效 | **Error** |
| 所有 `Include=` 指向的源文件/目录在磁盘上实际存在 | Warning |
| 至少声明一个文件条目（`IncludeFile`/`IncludeScript`/`IncludeFolder`/`ConfFile`），否则包为空 | Warning |

### ItemGroup 条目类型

所有条目都支持 MSBuild 风格的 `Condition` 属性，支持以下运算符和变量。

**变量**：`$(Distro)`、`$(Suite)`、`$(Arch)`（别名 `$(Architecture)`）、`$(Component)`、`$(UpstreamDistro)`、`$(UpstreamSuite)`、`$(UpstreamArch)`（别名 `$(UpstreamArchitecture)`）。此外 `$(UpstreamVersion)` 可在 `PackageVersion` 中用作模板变量，构建时自动替换为上游版本号。

**运算符**：

| 运算符 | 说明 | 示例 |
|--------|------|------|
| `==` | 等于 | `'$(Arch)' == 'amd64'` |
| `!=` | 不等于 | `'$(Suite)' != 'noble-addon'` |
| `and` | 逻辑与 | `'$(Suite)' == 'questing-addon' and '$(Arch)' == 'amd64'` |
| `or` | 逻辑或 | `'$(Suite)' == 'noble-addon' or '$(Suite)' == 'questing-addon'` |

`and` 优先级高于 `or`，字符串比较大小写不敏感。未指定 `Condition` 属性（或为空）表示该条目始终生效。

#### IncludeFile — 安装单个文件

```xml
<!--
  把一个文件原样安装到系统路径。
  适合图片、字体、数据文件、库文件等。
  Include = 相对于 .aosproj 的源路径
  Target  = 安装后的完整绝对路径，含文件名
-->
<IncludeFile Include="src/logo.svg" Target="/usr/share/pixmaps/anduinos-logo.svg" />

<!-- 带条件：只在 amd64 上包含特定库 -->
<IncludeFile
  Include="lib/amd64/libfoo.so"
  Target="/usr/lib/x86_64-linux-gnu/libfoo.so"
  Condition="'$(Arch)' == 'amd64'" />
```

**`Mode` 属性（可选）：**

`IncludeFile`、`IncludeScript`、`ConfFile` 支持可选的 `Mode` 属性，用于设置文件的 Unix 权限。
值为 3 位八进制字符串，如 `"755"`、`"644"`、`"600"`。

- 对 `IncludeFile`、`ConfFile` 和 `SystemdUnit`：不设 `Mode` 时默认为 `644`（不可执行）
- 对 `IncludeScript`：不设 `Mode` 时默认为 `755`（可执行）

```xml
<!-- 二进制文件设为 755（可执行） -->
<IncludeFile Include="build/my-binary" Target="/usr/bin/my-binary" Mode="755" />

<!-- 配置文件设为 644（仅 owner 可写） -->
<IncludeFile Include="config/defaults.json" Target="/etc/myapp/defaults.json" Mode="644" />

<!-- 不设 Mode，保留源文件原始权限 -->
<IncludeFile Include="data/logo.svg" Target="/usr/share/pixmaps/logo.svg" />
```

#### IncludeScript — 安装可执行脚本或二进制

```xml
<!--
  与 IncludeFile 相同，但安装后自动将目标文件权限设为 0755（可执行）。
  可通过 Mode 属性覆盖默认权限：
    <IncludeScript Include="bin/readonly-script" Target="/usr/bin/readonly-script" Mode="644" />
  不设 Mode 时默认 755。
  适合放在 /usr/bin/、/usr/sbin/、/usr/lib/xxx/bin/ 下的脚本或二进制。
-->
<IncludeScript Include="bin/my-tool" Target="/usr/bin/my-tool" />
```

#### IncludeFolder — 安装目录树

```xml
<!--
  递归安装整个目录。目录下的所有文件会保持相对结构
  安装到 Target 指定的路径下。
  Include = 相对于 .aosproj 的源目录路径
  Target  = 安装后的目录路径

  符号链接行为（v10.0.4 起）：
  - 文件符号链接（如 libfoo.so -> libfoo.so.1）会被原样保留为符号链接，
    不会展开（dereference）为实体文件拷贝。
  - 目录符号链接（如 codecs/alias -> codecs/real）会被原样保留为目录
    符号链接，不会递归进入。这避免了同一文件以多条路径重复出现在
    最终 .deb 包中，也杜绝了循环符号链接导致的无限枚举。
  - 普通文件和目录的行为不变：正常递归复制。
-->
<IncludeFolder Include="assets/" Target="/usr/share/anduinos/assets" />
```

#### ConfFile — 配置文件（受 dpkg 保护）

```xml
<!--
  安装一个配置文件，并将其路径写入 deb 的 conffiles 列表。
  效果：升级包时，若用户已修改该文件，dpkg 会提示是否用新版覆盖，
        而不是静默覆盖——这是 Debian 对用户配置的标准保护机制。
  适合放在 /etc/ 下的用户可编辑配置。
-->
<ConfFile Include="config/settings.conf" Target="/etc/anduinos/settings.conf" />
```

#### Dependency — 声明运行时依赖

```xml
<!--
  每个 Dependency 对应 deb control 文件 Depends 字段中的一项。
  所有条目在构建时合并，用 ", " 连接写入 Depends 字段。
  支持 Debian 版本约束语法：libfoo (>= 1.2)、libfoo (= 1.2.3) 等。
-->
<Dependency Include="libssl3" />
<Dependency Include="python3 (&gt;= 3.10)" />

<!--
  Condition 属性允许按 suite/arch 选择不同的依赖版本。
  常见场景：同一个库在不同 suite 里包名或 SONAME 不同。

  可用变量完整列表见上文 ItemGroup 条件语法说明（§ItemGroup 条目类型开头），
  常用：$(Suite)、$(Arch)、$(Distro)。字符串比较需加单引号。
-->
<Dependency Include="libssl3"    Condition="'$(Suite)' == 'resolute'" />
<Dependency Include="libssl3t64" Condition="'$(Suite)' == 'questing'" />
```

#### Provides / Conflicts / Replaces / Breaks — 条件属性

从 APKG CLI 10.0.63 / SDK 10.0.34 起，这四个原有 `PropertyGroup` 字段支持
元素级 `Condition`，可按架构或发行版选择完整的包关系值：

```xml
<PropertyGroup>
  <Provides Condition="'$(Arch)' == 'amd64'">grub-common (= 2.14), grub-efi-amd64 (= 2.14), grub-pc</Provides>
  <Provides Condition="'$(Arch)' == 'arm64'">grub-common (= 2.14), grub-efi-arm64 (= 2.14)</Provides>
  <Conflicts Condition="'$(Arch)' == 'amd64'">grub-efi-amd64, grub-pc</Conflicts>
  <Conflicts Condition="'$(Arch)' == 'arm64'">grub-efi-arm64</Conflicts>
  <Replaces Condition="'$(Arch)' == 'amd64'">grub-efi-amd64, grub-pc</Replaces>
  <Replaces Condition="'$(Arch)' == 'arm64'">grub-efi-arm64</Replaces>
  <Breaks Condition="'$(Suite)' == 'resolute'">old-boot-helper (&lt;&lt; 2.0)</Breaks>
</PropertyGroup>
```

每个字段按文件中的声明顺序计算，跨 `PropertyGroup` 也遵循相同规则：

- 没有条件或条件为空的声明始终匹配，旧的无条件写法保持原样。
- **最后一个匹配的声明整体替换字段值**，不追加或合并。公共包名需包含在完整值中。
- 条件不匹配时不赋值；因此可以先写无条件默认值，再写条件覆盖。
- 匹配到空值会清除之前的本地值。最终本地值为空时仍沿用原有上游回退规则；没有上游值则省略字段。

条件只支持写在字段元素上，`PropertyGroup` 上的条件不参与求值。
字段值不展开 `$(Arch)` 等变量，架构差异通过条件选择。

**兼容性边界：**旧版会忽略这些字段元素上的 `Condition`，新版会执行它。
已经这样写的项目需要检查语义；未使用条件的旧项目无需迁移。
使用条件属性的项目必须用上述版本或更新版本的 APKG 构建。

#### Recommends 与 Suggests — 推荐/可选依赖

`Recommends` 和 `Suggests` 直接作为 `<PropertyGroup>` 里的字符串填写，格式与 `Depends` 相同（逗号分隔，支持版本约束）。

```xml
<!--
  Recommends：强烈推荐，但非必须。
    - apt install 默认一并安装（除非用 --no-install-recommends）
    - apt remove 单独卸载推荐包时不会破坏当前包的依赖
    - 典型用途：元包（meta-package）列出它所代表的所有组件
-->
<Recommends>gnome-shell-extension-blur-my-shell, gnome-shell-extension-arcmenu</Recommends>

<!--
  Suggests：可选的锦上添花。
    - apt 不自动安装，仅作文字提示
    - 典型用途：列出可以增强此包功能但完全独立的工具
-->
<Suggests>gnome-tweaks</Suggests>
```

> **元包模式**：创建一个没有任何 `IncludeFile`/`IncludeFolder` 的包，全部内容只有 `Recommends`，
> 即可实现类似 `ubuntu-desktop` 的元包语义——安装它会拉入一组软件，但可以单独卸载其中任意一个而不报依赖错误。

#### SystemdUnit — systemd 服务单元

```xml
<!--
  安装一个 systemd .service 文件，并自动生成完整的 maintainer scripts：
    postinst (configure, 新装)  → systemctl enable + deb-systemd-invoke start
                                    (UsePreset=true 时改用 systemctl preset)
    postinst (configure, 升级)  → 对正在运行的服务执行 deb-systemd-invoke restart
    prerm    (remove)           → deb-systemd-invoke stop
    postrm   (remove/purge)     → systemctl disable + daemon-reload
  安装和升级保留管理员设置的永久或临时 mask。服务动作遵守 policy-rc.d。

  Include    = .service 文件相对于 .aosproj 的路径
  AutoEnable = true（默认）表示安装后立即 enable+start；
               false 表示只安装 unit 文件，不自动启动
  UsePreset  = true 时 postinst 使用 systemctl preset 代替 systemctl enable。
               用于包同时提供了 systemd preset 文件（如
               /usr/lib/systemd/system-preset/90-*.preset）的场景，
               让 systemd 按 preset 策略决定是否启用，而非硬启用。
               默认为 false。
  Mode       = 可选，Unix 权限（3 位八进制字符串，如 "644"）。
               不设时默认为 644（不可执行）。
-->
<SystemdUnit Include="service/my-daemon.service" AutoEnable="true" UsePreset="true" />
```

#### DpkgTrigger — dpkg 触发器

声明 dpkg trigger 关注（interest）或激活（activate）指令，每个条目对应生成的 `DEBIAN/triggers` 文件中的一行。dpkg 会在满足触发条件时自动调用此包的 postinst 或由其它包的触发器激活此包。

```xml
<!--
  声明一个 trigger interest，表示此包关注指定路径的变化。
  dpkg 会在目标路径被其他包修改后，自动触发此包的 postinst 脚本。

  Include  = 触发器名称，通常是一个文件系统路径（如 /etc/dconf/db）。
  Type     = 触发器指令类型，可选值：
             • "interest"          — 声明对此路径的兴趣（阻塞等待处理）
             • "interest-noawait"  — 声明兴趣但不阻塞（默认值）
             • "activate"          — 激活另一个包的触发器（阻塞等待处理）
             • "activate-noawait"  — 激活但不阻塞
             不设 Type 时默认为 "interest-noawait"。
  Condition = 可选，MSBuild 风格条件过滤，只在满足条件时才加入 triggers 文件。
-->
<DpkgTrigger Include="/etc/dconf/db" Type="interest-noawait" />

<!-- 多个触发器的典型用法示例 -->
<DpkgTrigger Include="/etc/dconf/db" Type="interest-noawait" />
<DpkgTrigger Include="/usr/share/glib-2.0/schemas" Type="interest" />
<DpkgTrigger Include="/etc/ld.so.conf.d" Type="activate-noawait" />
```

生成的 `DEBIAN/triggers` 文件内容（每行一个 `Type Name`）：

```
interest-noawait /etc/dconf/db
interest /usr/share/glib-2.0/schemas
activate-noawait /etc/ld.so.conf.d
```

#### PrebuildCommand — 预构建命令

```xml
<!--
  在打 deb 之前执行的 shell 命令，适合编译步骤或资源生成。
  执行顺序：上游解包（如果配置了 UpstreamSource）→ PrebuildCommand → IncludeFile 等文件覆盖。
  因此可以在 PrebuildCommand 中对上游文件执行 sed、patch 等操作，再让本地文件覆盖最终版本。
  Run = 要执行的命令（在 .aosproj 所在目录下执行）
-->
<PrebuildCommand Run="make release" />

<!-- 带条件：只在 amd64 上执行特定编译步骤 -->
<PrebuildCommand Run="make amd64-extras" Condition="'$(Arch)' == 'amd64'" />

<!-- 上游派生模式下修改上游文件 -->
<PrebuildCommand Run="sed -i 's/Ubuntu/AnduinOS/g' obj/$(Suite)_$(Arch)/etc/issue" />
```

#### PostInstallScript — 安装后脚本

```xml
<!--
  安装后由 dpkg 执行的自定义 shell 脚本（DEBIAN/postinst）。
  适合 systemd 之外的初始化操作（如创建用户、设置权限、初始化数据库）。
  多个条目按声明顺序追加到同一个 postinst 脚本中。
-->
<PostInstallScript Include="scripts/postinst.sh" />
```

#### PreRemoveScript — 卸载前脚本

```xml
<!--
  卸载前由 dpkg 执行的自定义 shell 脚本（DEBIAN/prerm）。
  适合服务停止之外需要额外清理的操作。
-->
<PreRemoveScript Include="scripts/prerm.sh" />
```

#### PreInstallScript — 安装前脚本

```xml
<!--
  安装前由 dpkg 执行的自定义 shell 脚本（DEBIAN/preinst）。
  适合安装前需要的准备工作（如备份旧数据、检查先决条件）。
  多个条目按声明顺序追加到同一个 preinst 脚本中。
-->
<PreInstallScript Include="scripts/preinst.sh" />
```

#### PostRemoveScript — 卸载后脚本

```xml
<!--
  卸载后由 dpkg 执行的自定义 shell 脚本（DEBIAN/postrm）。
  适合卸载后的残留清理操作（如删除日志、清理缓存）。
  systemd unit 的 disable + daemon-reload 会在自定义脚本之后自动追加。
-->
<PostRemoveScript Include="scripts/postrm.sh" />
```

### 完整示例（带条件依赖与构建矩阵）

```xml
<Project Sdk="Aiursoft.Apkg.Sdk">
  <PropertyGroup>
    <PackageName>anduinos-shell-ext</PackageName>
    <PackageVersion>2.1.0</PackageVersion>
    <PackageAuthors>AnduinOS Team &lt;dev@anduinos.com&gt;</PackageAuthors>
    <PackageDescription>AnduinOS GNOME Shell extensions</PackageDescription>
    <PackageHomepage>https://anduinos.com</PackageHomepage>
    <LicenseType>GPL-2.0</LicenseType>

    <!-- 目标发行版：anduinos（对应服务器上配置的仓库 Distro 名） -->
    <TargetDistro>anduinos</TargetDistro>

    <!--
      同时发布到两个 suite。
      apkg build --all 会产出 2 suites × 2 arches = 4 个 .deb 文件。
    -->
    <TargetSuites>resolute questing</TargetSuites>
    <TargetArchitectures>amd64 arm64</TargetArchitectures>

    <Component>main</Component>
  </PropertyGroup>

  <!-- 预构建步骤：生成资源文件 -->
  <ItemGroup>
    <PrebuildCommand Run="make assets" />
  </ItemGroup>

  <ItemGroup>
    <!--
      可执行工具，安装后可在终端直接运行 anduinos-shell-ext。
      IncludeScript 自动设置 0755 权限。
    -->
    <IncludeScript Include="bin/shell-ext" Target="/usr/bin/anduinos-shell-ext" />

    <!--
      GNOME Shell 扩展文件夹，整棵目录树都安装进去。
      安装后结构：/usr/share/gnome-shell/extensions/shell-ext@anduinos/
                    ├── extension.js
                    ├── metadata.json
                    └── ...
    -->
    <IncludeFolder Include="extension/" Target="/usr/share/gnome-shell/extensions/shell-ext@anduinos" />

    <!--
      用户可编辑的配置文件。写入 conffiles，升级时 dpkg 会保护用户改动。
    -->
    <ConfFile Include="config/shell-ext.conf" Target="/etc/anduinos/shell-ext.conf" />
  </ItemGroup>

  <ItemGroup>
    <!-- 所有 suite 共同依赖 -->
    <Dependency Include="gnome-shell (&gt;= 42)" />
    <Dependency Include="gir1.2-glib-2.0" />

    <!--
      libssl 在 resolute 和 questing 里包名不同（SONAME 变更），
      用 Condition 按 suite 分别声明。
    -->
    <Dependency Include="libssl3"    Condition="'$(Suite)' == 'resolute'" />
    <Dependency Include="libssl3t64" Condition="'$(Suite)' == 'questing'" />
  </ItemGroup>

  <ItemGroup>
    <!--
      后台辅助守护进程的 systemd unit。
      apkg build 自动生成 postinst/prerm/postrm，无需手写维护脚本。
    -->
    <SystemdUnit Include="service/shell-ext-helper.service" AutoEnable="true" />
  </ItemGroup>
</Project>
```

`apkg build --all` 对上述文件产出的构建矩阵：

```
resolute × amd64  →  bin/anduinos-shell-ext_2.1.0_resolute_amd64.deb
resolute × arm64  →  bin/anduinos-shell-ext_2.1.0_resolute_arm64.deb
questing × amd64  →  bin/anduinos-shell-ext_2.1.0_questing_amd64.deb
questing × arm64  →  bin/anduinos-shell-ext_2.1.0_questing_arm64.deb
```

resolute 的 amd64 包 `Depends` 字段将是：

```
gnome-shell (>= 42), gir1.2-glib-2.0, libssl3
```

questing 的 amd64 包 `Depends` 字段将是：

```
gnome-shell (>= 42), gir1.2-glib-2.0, libssl3t64
```

### AppStream 与 GNOME Software

图形应用可以直接在 `.aosproj` 中声明 Desktop Entry、图标和本地截图。Apkg 会把
Desktop Entry、图标及 Metainfo 安装进 `.deb`，把截图放进 `.apkg` 资源区并由
服务器托管，最后生成 GNOME Software 使用的 DEP-11 catalog 和图标索引。

```xml
<PropertyGroup>
  <AppStreamDeveloperName>AnduinOS</AppStreamDeveloperName>
</PropertyGroup>

<ItemGroup>
  <AppStreamApplication
      Include="data/com.anduinos.ufwall.desktop"
      Icon="data/com.anduinos.ufwall.svg" />

  <AppStreamScreenshot
      Include="screenshots/overview.png"
      Default="true"
      Caption="View firewall status and rules" />

  <AppStreamScreenshot
      Include="screenshots/rules.png"
      Caption="Create and manage application rules" />
</ItemGroup>
```

`AppStreamApplication` 的属性：

| 属性 | 必填 | 说明 |
|------|------|------|
| `Include` | 是 | `.desktop` 文件，相对于 `.aosproj` 所在目录 |
| `Icon` | 是 | SVG、PNG、JPEG 或 WebP 图标。SVG 安装到 hicolor `scalable/apps`，位图安装到 `256x256/apps` |
| `Metainfo` | 否 | 自定义标准 AppStream Metainfo。省略时由 Apkg 根据 `.desktop` 和项目属性生成 |

`AppStreamScreenshot` 的属性：

| 属性 | 必填 | 说明 |
|------|------|------|
| `Include` | 是 | PNG、JPEG 或 WebP 本地图片 |
| `AppId` | 多应用包必填 | 截图所属 AppStream component ID。单应用包自动推断 |
| `Default` | 否 | 是否为主截图；同一应用最多一个 `true` |
| `Caption` | 否 | 截图说明，建议不超过 100 字符 |
| `Locale` | 否 | Caption 语言，默认 `C`，例如 `zh-CN` |
| `Environment` | 否 | 可选桌面/主题标记，例如 `GNOME:dark` |

约束和行为：

- Desktop 文件名去掉 `.desktop` 后就是 component ID，例如
  `com.anduinos.ufwall.desktop` → `com.anduinos.ufwall`。
- 自动安装目标为 `/usr/share/applications`、`/usr/share/icons/hicolor` 和
  `/usr/share/metainfo/<component-id>.metainfo.xml`，不需要再重复写 `IncludeFile`。
- 截图不会进入 `.deb`，避免每个架构重复下载；服务器会验证 SHA-256、真实解码、
  清除图片元数据并按内容哈希去重。
- 每个应用最多 10 张截图，单张最大 14 MiB，建议至少 620px 宽、比例为 16:9。
- AppStream 条目是包级元数据，第一版不支持 `Condition`。
- Metainfo、Desktop Entry、图标或截图发生变化时，必须提升 `PackageVersion`。
  `deploy --skip-existing` 将同版本视为不可变，不会单独更新展示资源。
- 第一版只支持 desktop application 和静态图片，不支持视频或 Store 私有字段。

高级应用可通过 `Metainfo` 提供完整的标准元数据，例如 releases、OARS、provides
和硬件要求。Apkg 会校验 component ID，并继续负责仓库 catalog、缓存图标和本地截图；
如果同时声明了本地截图，仓库 catalog 中的 `<screenshots>` 将以 `.aosproj` 声明为准。

---

## 二、`manifest.xml` 格式（v2/v3）

`manifest.xml` 是 `apkg publish` **自动生成**、嵌入 `.apkg` 归档的分发清单，**不需要手写**。Apkg 服务器读取它来决定把哪个 `.deb` 放进哪个 APT 仓库。

普通包继续使用 v2。声明 `AppStreamApplication` 时使用 v3，并可在归档的
`appstream/<component-id>/screenshots/` 下携带本地截图。新客户端在上传 v3 前会查询
`/api/system/capabilities`，防止旧服务器静默忽略资源。

### 设计原则：六属性铁律

一个 `.apkg` 包包含**两类属性**：

| 类别 | 属性 | 位置 | 语义 |
|------|------|------|------|
| **死属性** | `Name`, `Distro`, `Component` | manifest 根 | 唯一确定一个 APKG 包。三要素一旦设定即不可变。改变任意一个即为全新包。 |
| **活属性** | `Version`, `Suite`, `Architecture` | manifest Entry | 每次上传可混合。一个 apkg 内可包含多个 `(Version, Suite, Arch)` 组合的 .deb 文件。 |

- **Version 不在 manifest XML 中**。服务端直接从 `.deb` 文件内部解析版本号 — deb 本身是版本号的唯一真实来源。
- 所有 Entry 共享同一个根层的 `Distro` 和 `Component`。一个 apkg 只面向一个发行版的一个组件。
- `(Name, Distro, Component)` 三元组在数据库中全局唯一。第一个上传该三元组的用户拥有其所有权，其他用户上传相同三元组会被拒绝（403）。

### 结构示例（对应上面的完整 `.aosproj`）

```xml
<?xml version="1.0" encoding="utf-8"?>
<ApkgPackage FormatVersion="2">

  <!-- ═══ 3 个死属性 — 包的唯一身份 ═══ -->
  <Name>anduinos-shell-ext</Name>
  <Distro>anduinos</Distro>
  <Component>main</Component>

  <!-- 包元信息（从 .aosproj PropertyGroup 映射） -->
  <Maintainer>AnduinOS Team &lt;dev@anduinos.com&gt;</Maintainer>
  <Description>AnduinOS GNOME Shell extensions</Description>
  <Homepage>https://anduinos.com</Homepage>
  <License>GPL-2.0</License>

  <!--
    Entries — 构建矩阵展开结果。
    每个 Entry = 一个 (Suite, Architecture) 组合 = 一个 .deb 文件。
    服务端按 (Distro, Suite, Architecture) 三元组定位目标仓库。
    Version 从 .deb 文件内部解析，不出现在 manifest 中。
  -->
  <Entries>
    <Entry>
      <DebFile>anduinos-shell-ext_2.1.0_resolute_amd64.deb</DebFile>
      <Suite>resolute</Suite>
      <Architecture>amd64</Architecture>
    </Entry>

    <Entry>
      <DebFile>anduinos-shell-ext_2.1.0_resolute_arm64.deb</DebFile>
      <Suite>resolute</Suite>
      <Architecture>arm64</Architecture>
    </Entry>

    <Entry>
      <DebFile>anduinos-shell-ext_2.1.0_questing_amd64.deb</DebFile>
      <Suite>questing</Suite>
      <Architecture>amd64</Architecture>
    </Entry>

    <Entry>
      <DebFile>anduinos-shell-ext_2.1.0_questing_arm64.deb</DebFile>
      <Suite>questing</Suite>
      <Architecture>arm64</Architecture>
    </Entry>
  </Entries>
</ApkgPackage>
```

### 根层字段（死属性 — 包身份）

| 字段 | 来源（`.aosproj`） | 说明 |
|------|-------------------|------|
| `FormatVersion` | `2` 或 `3` | 普通包为 v2；包含 AppStream application/resource 声明时为 v3 |
| `Name` | `PackageName` | 包名。三元组之一，不可变。 |
| `Distro` | `TargetDistro` | 目标发行版。三元组之一，不可变。 |
| `Component` | `Component` | APT 组件。三元组之一，不可变。 |
| `Maintainer` | `Maintainer` 或 `PackageAuthors` | 维护者 |
| `Description` | `PackageDescription` | 简介 |
| `Homepage` | `PackageHomepage` | 主页 |
| `License` | `LicenseType` | 许可证 |

### `<Entry>` 字段（活属性 — 每次上传可变）

| 字段 | 说明 |
|------|------|
| `DebFile` | `.apkg` 归档内 `.deb` 文件名。命名规则：`{Name}_{Version}_{Suite}_{Arch}.deb` |
| `Suite` | APT suite 名（如 `resolute`、`questing`） |
| `Architecture` | CPU 架构（`amd64`、`arm64`、`all`）。`all` 匹配任意架构仓库。 |

服务端根据 `(Distro, Suite, Architecture)` 元组定位目标仓库（`Distro` 来自根节点，`Suite` 和 `Architecture` 来自 Entry）。找不到匹配仓库时跳过该 Entry 并记录警告。

> ⚠️ **静默跳过陷阱**：`apkg push` 返回成功不代表所有 `.deb` 都进了仓库。如果服务器上没有配置匹配的仓库，对应的 `.deb` 会被静默丢弃，打包者不会收到任何错误提示。

#### 为什么发生：两层身份体系

Apkg 的 push 流程涉及**两套互相独立的三元组**，它们各司其职但只有一个交集字段 `Distro`：

| 层面 | 三元组 | 作用 | 失败后果 |
|------|--------|------|---------|
| **ApkgPackage 身份** | `(Name, Distro, Component)` | 确定"这是谁的包"、归属哪个用户、Revision 往哪累积 | **显式错误**（403 所有权冲突、manifest 格式错误） |
| **APT 仓库路由** | `(Distro, Suite, Architecture)` | 决定 `.deb` 文件落入哪个 AptRepository | **静默跳过**（仅服务端日志留一行 Warning） |

注意两个三元组的字段是**不同的**：
- 身份三元组包含 **`Component`**，不含 `Architecture`
- 路由三元组包含 **`Architecture`**，不含 `Component`

唯一的交集是 `Distro`。所以**即使你的 `Distro` 写对了（ApkgPackage 身份正常创建），只要 `Suite` 或 `Architecture` 与服务器上的仓库配置不一致，对应的 `.deb` 就会静默消失。**

#### 具体场景

假设你写了这样的 `.aosproj`：

```xml
<PackageName>my-tool</PackageName>
<TargetDistro>anduinos</TargetDistro>
<Component>main</Component>
<TargetSuites>noble-addon questing-addon</TargetSuites>
<TargetArchitectures>amd64</TargetArchitectures>
```

`apkg push` 时，身份三元组 `(my-tool, anduinos, main)` 正常命中 ApkgPackage。然后两个 Entry 分别路由：

```
Entry 1: (anduinos, noble-addon,    amd64) → 服务器上有这个仓库 ✅ → .deb 入库
Entry 2: (anduinos, questing-addon, amd64) → 服务器上没有这个仓库   ❌ → 跳过，丢弃
```

push 返回 200。你以为 questing 用户也能 `apt install my-tool`，实际上那个 `.deb` 已经被丢弃了。下次管理员创建 questing-addon 仓库后，你**必须重新 push 一次**——已丢弃的 .deb 不会自动恢复。

> **与 NuGet 的类比**：NuGet 服务器原样存储整个 .nupkg，TFM 匹配发生在**客户端**。如果管理员没配 `net10.0` feed，你以后配了就行，不需要重新上传。Apkg 不同——Suite/Architecture 路由发生在**服务端 push 时**，没匹配上就直接丢弃。这不是 Bug，而是 APT 仓库架构决定的：每个 `(Distro, Suite, Architecture)` 组合对应一个独立的仓库端点，服务端必须在 push 时决定 deb 存到哪。

#### 给包发布者

1. **Push 前先确认服务器上存在哪些仓库**。联系你的服务器管理员，确认你的 `TargetDistro`、`TargetSuites`、`TargetArchitectures` 对应的仓库都已创建。
2. **Push 后验证**。在目标机器上执行 `apt-cache show <你的包名>` 确认包是否在各个 suite 下都可见。如果只在一个 suite 下能看到，说明其他的被丢弃了。
3. **问题不是你的 `.aosproj` 写错了**——是服务器侧配置不完整。责任在仓库管理员，但你需要主动推动他们对齐配置。

#### 给服务器管理员

1. **仓库创建应当与包发布者的声明对齐**。如果你知道有包声明了 `TargetSuites="noble-addon questing-addon resolute-addon"`，就应当创建三个对应的 `AptRepository`，分别覆盖这三个 suite。
2. **在 Web UI 或文档中公开你的仓库矩阵**。让包发布者能查到：
   - 支持的 Distro 列表
   - 每个 Distro 下的 Suite 列表
   - 每个 Suite 支持的 Architecture 列表
3. **监控服务端日志**。`"No repository found for (Distro=X, Suite=Y, Arch=Z)"` 这类 Warning 意味着有包发布者的 `.deb` 被丢弃了——这通常是你需要新建仓库的信号。
4. **Component 不参与路由**。一个 AptRepository 的 Component 列表（如 `main restricted universe`）决定了该仓库**包含哪些组件**，但不影响路由匹配。路由只看 `(Distro, Suite, Architecture)`。

> 💡 **最佳实践**：服务器管理员和包发布者应共享一份"支持的构建矩阵"文档。例如 AnduinOS 的官方矩阵是：
>
> | Distro | Suite | Architectures |
> |--------|-------|--------------|
> | anduinos | noble-addon | amd64, arm64 |
> | anduinos | questing-addon | amd64, arm64 |
> | anduinos | resolute-addon | amd64, arm64 |
>
> 包发布者只声明这张表里存在的 `(Distro, Suite, Arch)` 组合，管理员保证所有声明的组合都有对应的仓库。两边对齐就不会有静默丢失。

排查方法：检查服务器日志中的 `"No repository found"` 警告，或在目标机器上执行 `apt-cache show <pkgname>` 确认包是否可见。

### Component 冲突陷阱：改 Component 不会绕过 slot dedup

与 Suite/Arch 的路由问题不同，Component 面临的是**另一个维度的陷阱**。如果你改了 `.aosproj` 的 `<Component>`，想把同一个包推到同一个仓库的不同组件，**第二次 push 会被服务端 409 拒绝**。

#### 为什么：三层身份体系中 Component 的位置

| 层面 | 实体 | Component 是否在唯一键中 | 效果 |
|------|------|------------------------|------|
| ApkgPackage 身份 | `ApkgPackage` | **是** — `(Name, Distro, Component)` | 改 Component → 全新包家族 ✅ |
| LocalPackage 去重 | `ApkgDebPackage` | **否** — `(RepositoryId, Package, Version, Architecture)` | 改 Component → 仍然冲突 ❌ |
| APT 输出 | `AptPackage` | 是 — `(Package, Version, Architecture, Component)` | 到不了这一层 |

`ApkgPackage` 层会正确识别为新包，但 `DebUploadService` 的 slot conflict 检查用的是 `(RepositoryId, Package, Version, Architecture)` —— Component 不在其中。只要这四个字段相同，无论 Component 改成了什么，第二次 push 都会返回 **409 Conflict**。

#### 这不是 Bug

同一个仓库、同一个 `(Distro, Suite, Architecture)` 组合下，同一个包以相同版本出现在两个 Component 中在 APT 协议层面会造成混淆——APT 客户端看到两份完全相同的条目，Pin-Priority 无法区分。Apkg 的设计选择是"一个包只属于一个 Component"，这个限制是**有意为之**。

#### 给包发布者

- **改 Component 意味着换包的身份**。新的 Component 会创建新的 `ApkgPackage` 家族（可能由不同用户拥有），这是合法的。
- **但如果目标仓库已经有同 (Package, Version, Architecture) 的包**——不管它是哪个 Component 来的——push 会被拒绝。
- **如果你确实需要跨 Component 迁移**：先在服务器上 disable 旧 Component 下的 LocalPackage，再用新 Component 重新 push。

#### 给服务器管理员

- **409 Conflict 不是你的服务器配置问题**——是包发布者的 push 内容与已有数据冲突。
- 如果你在日志中看到 409，告诉包发布者先 disable 旧包再重试，而不是让你在服务器侧做什么。

---

## 三、CLI 工作流

### 主工作流（aosproj 模式）

```
apkg new       → 创建 .aosproj 骨架
apkg add       → 往 .aosproj 追加文件条目
apkg lint      → 验证 .aosproj 语法和文件存在性（见上方规则表）
apkg build     → 默认构建全部 TargetSuites × TargetArchitectures；--suite/--arch 限定单个目标
apkg publish   → 自动 lint + build（默认全部 target）+ 打包为 bin/<name>.apkg；--no-build 跳过构建
apkg push      → 上传 .apkg 到 Apkg 服务器
```

### 旧命令（legacy，未来可能废弃）

```
apkg install    → 从本地 .apkg 解出匹配当前系统的 .deb 并执行 dpkg -i
apkg add-source → 在当前机器添加 Apkg APT 源到 /etc/apt/sources.list.d/
apkg unpack     → 解包 .apkg 归档（自动选择匹配当前系统的 .deb）
```

### `apkg build` 构建矩阵

`TargetSuites` × `TargetArchitectures` 的笛卡尔积产出所有 `.deb`：

```
TargetSuites:        resolute questing
TargetArchitectures: amd64 arm64

产出：
  bin/pkg_1.0.0_resolute_amd64.deb
  bin/pkg_1.0.0_resolute_arm64.deb
  bin/pkg_1.0.0_questing_amd64.deb
  bin/pkg_1.0.0_questing_arm64.deb
```

构建时会在 `obj/<suite>_<arch>/` 下生成临时暂存目录（含 `DEBIAN/` 控制文件和所有已复制的载荷文件），然后调用 `dpkg-deb --build`。构建失败时可在此目录检查生成内容，正常完成后可安全删除。

不带参数默认构建完整矩阵（等同于 `--all`）；使用 `--suite` / `--arch` 限定单个目标。

### `apkg push` 参数

```bash
apkg push bin/anduinos-shell-ext.apkg \
  --source https://apkg-dev.aiursoft.com \
  --api-key <你的 API Key>
```
