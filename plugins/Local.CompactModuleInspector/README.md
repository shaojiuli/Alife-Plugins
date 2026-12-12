# 通用模块说明折叠

安装位置：Storage/Plugins/Local.CompactModuleInspector。
使用 Alife 的 SideBarItem 全局 UI 扩展点自动挂载，无需勾选到角色，不占用模型/API。
所有使用 Alife 5.5.2 标准 ModuleDetailView 布局的模块详情页，元数据卡片默认收起；右上角「模块说明」切换显示。展开后仍可使用原来的重载、打开文件夹等入口。
灵枢专用样式和按钮已移除，避免双重控制。未修改 Alife 客户端 DLL、模型参数或角色配置。
实际验证：OpenAI语言模型页默认收起、点击展开后原卡片恢复、再次点击收起；切换到消息过滤页仍生效。
实现使用标准详情容器的 CSS 选择器，Alife 后续若更改布局可能需要适配。卸载此插件可恢复原界面。
备份：E:\Python\private\Alife\SetupBackup\universal-module-fold-20261205-183501。
