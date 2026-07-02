# Makefile for ClawCode - 快速构建和部署

.PHONY: build publish install uninstall update service portable clean help check

PROJECT_PATH := ./src/ClawCode.TUI/ClawCode.TUI.csproj
BUILD_DIR := ./build
PUBLISH_DIR := $(BUILD_DIR)/release
PORTABLE_DIR := ./dist/ClawCode-portable

help:
	@echo "========================================"
	@echo "ClawCode 快速构建命令"
	@echo "========================================"
	@echo ""
	@echo "基础命令:"
	@echo "  make build         - 编译程序（调试配置）"
	@echo "  make release       - 编译发布版本"
	@echo "  make test          - 运行测试"
	@echo "  make clean         - 清理编译文件"
	@echo ""
	@echo "部署命令:"
	@echo "  make install       - 一键安装到系统"
	@echo "  make uninstall     - 卸载程序"
	@echo "  make update        - 更新到最新版本"
	@echo "  make portable      - 生成便携版本"
	@echo ""
	@echo "系统服务命令:"
	@echo "  make service       - 安装为 Windows 服务"
	@echo "  make service-uninstall - 卸载 Windows 服务"
	@echo ""
	@echo "维护命令:"
	@echo "  make check         - 检查环境"
	@echo "  make publish       - 生成发布文件"
	@echo ""

build:
	@echo [1/2] 编译程序...
	dotnet build $(PROJECT_PATH) -c Debug
	@echo [2/2] 编译完成

release:
	@echo [1/2] 编译发布版本...
	dotnet build $(PROJECT_PATH) -c Release
	@echo [2/2] 编译完成

test:
	@echo 运行测试...
	dotnet test --configuration Release --no-build

clean:
	@echo 清理编译文件...
	dotnet clean $(PROJECT_PATH)
	rmdir /s /q $(BUILD_DIR) 2>nul || true
	rmdir /s /q ./bin 2>nul || true
	rmdir /s /q ./obj 2>nul || true
	@echo 清理完成

publish:
	@echo [1/3] 清理旧文件...
	if exist "$(PUBLISH_DIR)" rmdir /s /q "$(PUBLISH_DIR)"
	@echo [2/3] 编译发布版本...
	dotnet publish $(PROJECT_PATH) -c Release -o "$(PUBLISH_DIR)" --self-contained -r win-x64 /p:PublishReadyToRun=true
	@echo [3/3] 发布完成: $(PUBLISH_DIR)

install:
	@echo 运行安装脚本...
	@if exist "deploy-install.bat" (deploy-install.bat) else (powershell -ExecutionPolicy Bypass -File deploy-install.ps1)

uninstall:
	@echo 运行卸载脚本...
	@deploy-uninstall.bat

update:
	@echo 运行更新脚本...
	@deploy-update.bat

portable:
	@echo 生成便携版本...
	@powershell -ExecutionPolicy Bypass -File deploy-portable.ps1

service:
	@echo 安装 Windows 服务...
	@powershell -ExecutionPolicy Bypass -File deploy-service-install.ps1

service-uninstall:
	@echo 卸载 Windows 服务...
	@deploy-service-uninstall.bat

check:
	@echo 检查环境...
	@powershell -ExecutionPolicy Bypass -File scripts/check-environment.ps1

.DEFAULT_GOAL := help
