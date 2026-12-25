"""Bound actual bytes read and written even when ZIP metadata is inconsistent."""


class Budget:
    def __init__(self, limit):
        self.left = limit

    def copy(self, source, output, declared, checkpoint=None):
        if not 0 <= declared <= self.left:
            raise ValueError("归档解压大小超过限制")
        remaining = declared
        while True:
            if checkpoint and declared > 1024 * 1024:
                checkpoint()
            chunk = source.read(min(1024 * 1024, remaining + 1))
            if not chunk:
                break
            if len(chunk) > remaining or len(chunk) > self.left:
                raise ValueError("归档实际内容超过声明大小或解压上限")
            output.write(chunk)
            remaining -= len(chunk)
            self.left -= len(chunk)
        if remaining:
            raise ValueError("归档文件内容不完整")
