# PyiCloud

WindowsCalendar 的可选提醒事项组件通过本机 Python 3.12 调用 [PyiCloud 2026.12.4](https://github.com/timlaing/pyicloud/tree/932e90af7185d5d297e204ccb3ebb2dc8eec8654)，见 [MIT 许可](LICENSE)。发行包不内置解释器、上游 wheel 或账户配置。安装脚本按 requirements.txt 中的 SHA-256 固定 Windows x64 依赖。

- 会话隔离与登录使用上游 pyicloud/base.py、session.py、cookie_jar.py。
- CloudKit 记录投影、分页和有条件的原子提交依赖 pyicloud/common/cloudkit/ 和 pyicloud/services/reminders/ 下的 service.py、client.py、_constants.py、_reads.py、_writes.py、_mappers.py、_protocol.py。部分接口为内部实现，升级需重新核验。
- 备忘录依赖同一固定版本的 pyicloud/services/notes/ 下的 service.py、client.py、encoding.py、table_encoding.py、protobuf/notes_pb2.py、models/write.py 以及 pyicloud/common/cloudkit/client.py。设备正文适配调用现有的文档、历史和字段校验，正文和关联对象用同一受限写入通道提交。项目自行实现正文投影、附件关联和原子回读核对，未复制外部账户或数据。升级时复核内部函数和消息结构。
- 旧版只读入口参考 [1.0.0](https://github.com/timlaing/pyicloud/tree/332cc9fa767862480c27253233c2cfdf9f2ea0d9) 的 pyicloud/base.py、pyicloud/services/reminders.py。不安装旧版依赖。

此功能依赖第三方实现的 Apple 网页接口。WindowsCalendar 不隶属于 Apple。
